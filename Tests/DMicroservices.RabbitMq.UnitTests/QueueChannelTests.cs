using DMicroservices.RabbitMq.Base;
using DMicroservices.RabbitMq.Model;
using RabbitMQ.Client;
using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace DMicroservices.RabbitMq.UnitTests
{
    // Kuyruk pasif olarak sorgulanır, yoksa ikinci bir kanalda oluşturulur.
    // Hata durumunda açılan kanallar açık bırakılmaz: pasif sorgu hata verirse ilk kanal, kuyruk oluşturma da hata verirse ikinci kanal kapatılır.
    [Collection("RabbitMq")]
    public class QueueChannelTests : RabbitMqTestBase
    {
        public static IEnumerable<object[]> ChannelMethods =>
            new[] { "GetChannel", "GetChannel(priority)", "GetPublishChannel", "GetPublishChannel(priority)" }.Select(name => new object[] { name });

        private static IModel Open(string method)
        {
            switch (method)
            {
                case "GetChannel": return RabbitMqConnection.Instance.GetChannel("q");
                case "GetChannel(priority)": return RabbitMqConnection.Instance.GetChannel("q", (byte)5);
                case "GetPublishChannel": return RabbitMqConnection.Instance.GetPublishChannel("q");
                default: return RabbitMqConnection.Instance.GetPublishChannel("q", (byte)5);
            }
        }

        private static string Owner(string method) => method.StartsWith("GetPublish") ? "publish" : "consumer";

        private static Dictionary<string, int> FailCounts(FakeConnections connections, string method)
        {
            return method.StartsWith("GetPublish") ? connections.PublishFailCounts : connections.ConsumerFailCounts;
        }

        [Theory]
        [MemberData(nameof(ChannelMethods))]
        public void FirstChannel_IsDisposed_WhenPassiveDeclareFails(string method)
        {
            var connections = new FakeConnections();
            FailCounts(connections, method)["IModel.QueueDeclarePassive"] = 1;

            IModel channel = Open(method);

            string owner = Owner(method);
            Assert.NotNull(channel);
            Assert.Equal(2, connections.Count(owner + ":IConnection.CreateModel"));
            Assert.Equal(1, connections.Count(owner + ":IModel.QueueDeclare"));
            // Yalnızca ilk kanal kapatılır; dönen kanal çağırana aittir.
            Assert.Equal(1, connections.Count(owner + ":IDisposable.Dispose"));
        }

        [Theory]
        [MemberData(nameof(ChannelMethods))]
        public void BothChannels_AreDisposed_WhenQueueDeclareAlsoFails(string method)
        {
            var connections = new FakeConnections();
            FailCounts(connections, method)["IModel.QueueDeclarePassive"] = 100;
            FailCounts(connections, method)["IModel.QueueDeclare"] = 100;

            Assert.ThrowsAny<Exception>(() => Open(method));

            // Publish yolu kanal açmayı 3 kez dener; her denemede iki kanal açılır ve ikisi de kapatılır.
            string owner = Owner(method);
            int opened = connections.Count(owner + ":IConnection.CreateModel");
            Assert.Equal(owner == "publish" ? 6 : 2, opened);
            Assert.Equal(opened, connections.Count(owner + ":IDisposable.Dispose"));
        }

        private static readonly ExchangeContent Exchange = new ExchangeContent { ExchangeName = "ex", ExchangeType = "direct", RoutingKey = "key" };

        public static IEnumerable<object[]> ExchangeDeclarations =>
            new[] { "IModel.ExchangeDeclare", "IModel.QueueDeclare", "IModel.QueueBind" }.Select(call => new object[] { call });

        // Exchange kanalı açılırken tanımlamalardan biri hata verirse kanal açık bırakılmaz.
        [Theory]
        [MemberData(nameof(ExchangeDeclarations))]
        public void ExchangeChannel_IsDisposed_WhenDeclarationFails(string failingCall)
        {
            var connections = new FakeConnections();
            connections.ConsumerFailCounts[failingCall] = 1;

            Assert.ThrowsAny<Exception>(() => RabbitMqConnection.Instance.GetExchangeChannel(Exchange, "q", true));

            Assert.Equal(1, connections.Count("consumer:IConnection.CreateModel"));
            Assert.Equal(1, connections.Count("consumer:IDisposable.Dispose"));
        }

        [Fact]
        public void ExchangeChannel_IsReturnedOpen_WhenDeclarationsSucceed()
        {
            var connections = new FakeConnections();

            IModel channel = RabbitMqConnection.Instance.GetExchangeChannel(Exchange, "q", true);

            Assert.NotNull(channel);
            Assert.Equal(1, connections.Count("consumer:IModel.QueueBind"));
            Assert.Equal(0, connections.Count("consumer:IDisposable.Dispose"));
        }
    }
}
