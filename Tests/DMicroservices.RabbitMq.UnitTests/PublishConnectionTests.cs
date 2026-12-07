using DMicroservices.RabbitMq.Base;
using DMicroservices.RabbitMq.Producer;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Xunit;

namespace DMicroservices.RabbitMq.UnitTests
{
    // RabbitMqPublisher<T> kanallarını consumer'ların bağlantısından ayrı publish bağlantısından açar;
    // kanal açılamazsa 1 sn arayla toplam 3 kez dener.
    [Collection("RabbitMq")]
    public class PublishConnectionTests : RabbitMqTestBase
    {
        private static readonly Msg Message = new Msg { Id = 1 };
        private static readonly Dictionary<string, object> Headers = new Dictionary<string, object> { { "h", "v" } };
        private static readonly List<string> Texts = new List<string> { "a", "b" };

        // (publisher metodu, publish bağlantısının kanalında beklenen çağrı, metot)
        private static readonly (string Name, string Expected, Action<RabbitMqPublisher<Msg>> Call)[] PublisherCalls =
        {
            ("Publish(queue, message)", "IModel.BasicPublish", p => p.Publish("q", Message)),
            ("PublishWithStatus(queue, message)", "IModel.BasicPublish", p => p.PublishWithStatus("q", Message)),
            ("PublishWithStatus(queue, message, priority)", "IModel.BasicPublish", p => p.PublishWithStatus("q", Message, (byte)5)),
            ("Publish(queue, List<T>)", "IBasicPublishBatch.Publish", p => p.Publish("q", new List<Msg> { Message, Message })),
            ("Publish(queue, List<string>, headers)", "IBasicPublishBatch.Publish", p => p.Publish("q", Texts, Headers)),
            ("PublishWithStatus(queue, List<string>, headers)", "IBasicPublishBatch.Publish", p => p.PublishWithStatus("q", Texts, Headers)),
            ("Publish(queue, message, headers)", "IModel.BasicPublish", p => p.Publish("q", Message, Headers)),
            ("PublishWithStatus(queue, message, headers)", "IModel.BasicPublish", p => p.PublishWithStatus("q", Message, Headers)),
            ("PublishWithStatus(queue, message, headers, priority)", "IModel.BasicPublish", p => p.PublishWithStatus("q", Message, Headers, (byte)5)),
            ("Publish(queue, message, headers, priority)", "IModel.BasicPublish", p => p.Publish("q", Message, Headers, (byte)5)),
            ("Publish(queue, message, priority)", "IModel.BasicPublish", p => p.Publish("q", Message, (byte)5)),
            ("PublishExchange(exchange, key, message)", "IModel.BasicPublish", p => p.PublishExchange("ex", "key", Message)),
            ("PublishExchange(exchange, key, message, headers)", "IModel.BasicPublish", p => p.PublishExchange("ex", "key", Message, Headers)),
            ("MessageCount(queue, priority)", "IModel.MessageCount", p => p.MessageCount("q", (byte)5)),
            ("MessageCount(queue)", "IModel.MessageCount", p => p.MessageCount("q")),
        };

        public static IEnumerable<object[]> PublisherCallNames => PublisherCalls.Select(c => new object[] { c.Name });

        [Theory]
        [MemberData(nameof(PublisherCallNames))]
        public void PublisherMethod_OpensChannelOnPublishConnection(string name)
        {
            var call = PublisherCalls.Single(c => c.Name == name);
            var connections = new FakeConnections();

            call.Call(RabbitMqPublisher<Msg>.Instance);

            Assert.Equal(0, connections.CountPrefix("consumer:"));
            Assert.True(connections.Count("publish:IConnection.CreateModel") >= 1);
            Assert.Equal(1, connections.Count("publish:" + call.Expected));
            Assert.True(connections.Count("publish:IDisposable.Dispose") >= 1);
        }

        [Fact]
        public void Publish_ReturnsFalse_WhenPublishConnectionCannotBeOpened()
        {
            // Publish bağlantısı kapalı ve RABBITMQ_URI boş olduğu için yenisi kurulamaz; consumer bağlantısına düşülmez.
            var connections = new FakeConnections { PublishOpen = false };

            bool result = RabbitMqPublisher<Msg>.Instance.PublishWithStatus("q", Message);

            Assert.False(result);
            Assert.Equal(0, connections.CountPrefix("consumer:"));
        }

        [Fact]
        public void GetChannel_StillUsesConsumerConnection()
        {
            var connections = new FakeConnections();

            RabbitMqConnection.Instance.GetChannel("q");

            Assert.Equal(1, connections.Count("consumer:IConnection.CreateModel"));
            Assert.Equal(0, connections.CountPrefix("publish:"));
        }

        // Bir denemede kanal iki kez açılmaya çalışılır (passive declare + fallback); 2 hata = başarısız ilk deneme.
        [Fact]
        public void Publish_Succeeds_WhenChannelOpensOnSecondAttempt()
        {
            var connections = new FakeConnections();
            connections.PublishFailCounts["IConnection.CreateModel"] = 2;
            var watch = Stopwatch.StartNew();

            bool result = RabbitMqPublisher<Msg>.Instance.PublishWithStatus("q", Message);

            watch.Stop();
            Assert.True(result);
            Assert.Equal(3, connections.Count("publish:IConnection.CreateModel"));
            Assert.Equal(1, connections.Count("publish:IModel.BasicPublish"));
            Assert.InRange(watch.ElapsedMilliseconds, 900, 2500);
            Assert.Equal(0, connections.CountPrefix("consumer:"));
        }

        [Fact]
        public void Publish_ReturnsFalse_AfterThreeFailedAttempts()
        {
            var connections = new FakeConnections();
            connections.PublishFailCounts["IConnection.CreateModel"] = 100;
            var watch = Stopwatch.StartNew();

            bool result = RabbitMqPublisher<Msg>.Instance.PublishWithStatus("q", Message);

            watch.Stop();
            Assert.False(result);
            Assert.Equal(6, connections.Count("publish:IConnection.CreateModel"));
            Assert.Equal(0, connections.Count("publish:IModel.BasicPublish"));
            Assert.InRange(watch.ElapsedMilliseconds, 1900, 3500);
        }

        // Mesaj yazıldıktan sonraki hata tekrar denenmez; aynı mesaj iki kez gitmez.
        [Fact]
        public void Publish_IsNotRetried_WhenFailureHappensAfterMessageWritten()
        {
            var connections = new FakeConnections();
            connections.PublishFailCounts["IModel.MessageCount"] = 100;
            var watch = Stopwatch.StartNew();

            uint result = RabbitMqPublisher<Msg>.Instance.Publish("q", Message);

            watch.Stop();
            Assert.Equal(0u, result);
            Assert.Equal(1, connections.Count("publish:IConnection.CreateModel"));
            Assert.Equal(1, connections.Count("publish:IModel.BasicPublish"));
            Assert.InRange(watch.ElapsedMilliseconds, 0, 500);
        }

        [Fact]
        public void PublishExchange_Succeeds_WhenChannelOpensOnSecondAttempt()
        {
            var connections = new FakeConnections();
            connections.PublishFailCounts["IConnection.CreateModel"] = 1;

            RabbitMqPublisher<Msg>.Instance.PublishExchange("ex", "key", Message);

            Assert.Equal(2, connections.Count("publish:IConnection.CreateModel"));
            Assert.Equal(1, connections.Count("publish:IModel.BasicPublish"));
        }
    }
}
