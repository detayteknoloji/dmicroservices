using DMicroservices.RabbitMq.Base;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using System;
using System.Collections.Concurrent;
using System.Threading;
using Xunit;

namespace DMicroservices.RabbitMq.UnitTests
{
    // İki mesaj aynı consumer nesnesinde aynı anda işlenmez:
    // kapanmış kanalın teslimi handler'a verilmez, kapanan kanalın çalışan callback'i dönmeden consumer yeniden başlatılmaz.
    // Testler kütüphanenin beklemelerini (BasicConsumer<T> 10 sn, BasicRawConsumer 3 sn) beklediği için yavaştır.
    [Collection("RabbitMq")]
    public class InFlightDeliveryTests : RabbitMqTestBase
    {
        private static readonly ShutdownEventArgs ChannelError = new ShutdownEventArgs(ShutdownInitiator.Peer, 406, "test");

        private static int ShutdownDelayMs(string kind) => kind == "BasicConsumer<T>" ? 10000 : 3000;

        // Elle ack'te kapanmış kanalın mesajı broker'da kuyruğa dönmüştür; handler çağrılmaz, ack ya da nack atılmaz.
        [Theory]
        [MemberData(nameof(ConsumerKinds))]
        public void DeliveryFromClosedChannel_IsNotHandled(string kind)
        {
            var rig = new Rig(Create(kind));
            int handled = 0;
            rig.Consumer.Handler = e => Interlocked.Increment(ref handled);

            rig.FA.Open = false;
            Rig.Deliver(rig.ConsumerA, 1);

            Assert.Equal(0, handled);
            Assert.Empty(rig.FA.Calls);
        }

        // Otomatik ack'te teslim edilmiş mesaj kuyruğa dönmez; kanal kapansa da işlenir.
        [Theory]
        [MemberData(nameof(ConsumerKinds))]
        public void DeliveryFromClosedChannel_IsHandled_ForAutoAckConsumer(string kind)
        {
            var rig = new Rig(Create(kind));
            rig.Consumer.AutoAckValue = true;
            int handled = 0;
            rig.Consumer.Handler = e => Interlocked.Increment(ref handled);

            rig.FA.Open = false;
            Rig.Deliver(rig.ConsumerA, 1);

            Assert.Equal(1, handled);
        }

        // Kanal, callback'i çalışırken kapanır: callback dönene kadar yeni kanal açılmaz, dönünce consumer yeniden başlar.
        [Theory]
        [MemberData(nameof(ConsumerKinds))]
        public void Restart_WaitsUntilRunningCallbackReturns(string kind)
        {
            var connections = new FakeConnections();
            ITestConsumer consumer = Create(kind);
            var entered = new ManualResetEventSlim(false);
            var release = new ManualResetEventSlim(false);
            consumer.Handler = e => { entered.Set(); release.Wait(); };
            consumer.StartConsume().Wait();
            EventingBasicConsumer old = CurrentConsumer(consumer);
            connections.Clear();

            var callback = new Thread(() => Rig.Deliver(old, 1)) { IsBackground = true };
            callback.Start();
            Assert.True(entered.Wait(5000));

            old.HandleModelShutdown(old.Model, ChannelError);
            Thread.Sleep(ShutdownDelayMs(kind) + 4000);

            Assert.Equal(0, connections.Count("consumer:IConnection.CreateModel"));
            Assert.Same(old, CurrentConsumer(consumer));

            release.Set();
            Assert.True(callback.Join(5000));
            Thread.Sleep(3500);

            Assert.Equal(1, connections.Count("consumer:IConnection.CreateModel"));
            Assert.True(consumer.ConsumerListening);
            Assert.NotSame(old, CurrentConsumer(consumer));
        }

        // Bekleme RABBIT_DRAIN_TIMEOUT_SECONDS'ı aşınca ConsumerAlertNotifier çağrılır; consumer yine de callback dönmeden başlamaz.
        [Theory]
        [MemberData(nameof(ConsumerKinds))]
        public void Restart_RaisesDrainAlert_WhileCallbackKeepsRunning(string kind)
        {
            var connections = new FakeConnections();
            var alerts = new ConcurrentQueue<string>();
            var release = new ManualResetEventSlim(false);
            Environment.SetEnvironmentVariable("RABBIT_DRAIN_TIMEOUT_SECONDS", "2");
            ConsumerAlertNotifier.DrainTimeoutAlert = (queueName, message) => alerts.Enqueue(queueName);
            try
            {
                ITestConsumer consumer = Create(kind);
                var entered = new ManualResetEventSlim(false);
                consumer.Handler = e => { entered.Set(); release.Wait(); };
                consumer.StartConsume().Wait();
                EventingBasicConsumer old = CurrentConsumer(consumer);
                connections.Clear();

                var callback = new Thread(() => Rig.Deliver(old, 1)) { IsBackground = true };
                callback.Start();
                Assert.True(entered.Wait(5000));

                old.HandleModelShutdown(old.Model, ChannelError);
                Thread.Sleep(ShutdownDelayMs(kind) + 5000);

                Assert.NotEmpty(alerts);
                Assert.All(alerts, queueName => Assert.StartsWith("unit-test-", queueName));
                Assert.Equal(0, connections.Count("consumer:IConnection.CreateModel"));

                release.Set();
                Assert.True(callback.Join(5000));
                Thread.Sleep(3500);

                Assert.Equal(1, connections.Count("consumer:IConnection.CreateModel"));
                Assert.True(consumer.ConsumerListening);
            }
            finally
            {
                release.Set();
                ConsumerAlertNotifier.DrainTimeoutAlert = null;
                Environment.SetEnvironmentVariable("RABBIT_DRAIN_TIMEOUT_SECONDS", null);
            }
        }
    }
}
