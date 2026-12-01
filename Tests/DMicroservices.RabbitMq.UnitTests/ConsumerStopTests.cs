using DMicroservices.RabbitMq.Consumer;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace DMicroservices.RabbitMq.UnitTests
{
    // StopConsume / StartConsume / ChangePrefetchCount: bilerek durdurma kapatma döngüsünü tetiklemez, kanal açık kalmaz,
    // durdurulan consumer kendiliğinden başlamaz, yeniden başlatılan consumer kanal koparsa yeniden bağlanır.
    // Testler kütüphanenin beklemelerini (StopConsume 15 sn; kapatma BasicConsumer<T> 10 sn, BasicRawConsumer 3 sn) beklediği için yavaştır.
    [Collection("RabbitMq")]
    public class ConsumerStopTests : RabbitMqTestBase
    {
        private const string ConsumerTag = "ctag-test";
        private static readonly ShutdownEventArgs ChannelError = new ShutdownEventArgs(ShutdownInitiator.Peer, 406, "test");
        private static readonly ShutdownEventArgs ChannelClosedByClient = new ShutdownEventArgs(ShutdownInitiator.Application, 200, "Goodbye");

        private static int ShutdownDelayMs(string kind) => kind == "BasicConsumer<T>" ? 10000 : 3000;

        private static bool Flag(object consumer, string field)
        {
            return (bool)LibraryType(consumer).GetField(field, Private).GetValue(consumer);
        }

        // Consumer'ı başlatır ve broker'ın consume-ok yanıtını taklit eder: consumer tag atanır, IsRunning true olur.
        private static ITestConsumer Start(string kind, bool autoAck = false)
        {
            ITestConsumer consumer = Create(kind);
            consumer.AutoAckValue = autoAck;
            consumer.StartConsume().Wait();
            CurrentConsumer(consumer).HandleBasicConsumeOk(ConsumerTag);
            return consumer;
        }

        private static void BrokerDown(FakeConnections connections)
        {
            lock (connections.Log)
                connections.ConsumerFailCounts["IConnection.CreateModel"] = 100000;
        }

        private static void BrokerUp(FakeConnections connections)
        {
            lock (connections.Log)
                connections.ConsumerFailCounts["IConnection.CreateModel"] = 0;
            connections.Clear();
        }

        [Theory]
        [MemberData(nameof(ConsumerKinds))]
        public void Stop_CancelsOnBrokerThenClosesChannel_AndItsOwnSignalsDoNotRestart(string kind)
        {
            var connections = new FakeConnections();
            ITestConsumer consumer = Start(kind);
            EventingBasicConsumer stopped = CurrentConsumer(consumer);
            int handled = 0;
            consumer.Handler = e => Interlocked.Increment(ref handled);
            connections.Clear();

            Task stop = ((IConsumer)consumer).StopConsume();
            Thread.Sleep(2000);
            // Elle ack'li consumer durdurulurken gelen mesaj callback'e verilmez; kanal kapanınca kuyruğa döner.
            Rig.Deliver(stopped, 1);
            stop.Wait();

            Assert.Equal(0, handled);
            Assert.Equal(1, connections.Count("consumer:IModel.BasicCancel"));
            Assert.Equal(1, connections.Count("consumer:IDisposable.Dispose"));
            Assert.True(connections.IndexOf("consumer:IModel.BasicCancel") < connections.IndexOf("consumer:IDisposable.Dispose"));
            Assert.False(consumer.ConsumerListening);

            // Broker'ın iptal onayı ve kanalın kapanışı consumer'a sinyal olarak düşer; durdurulan consumer yeniden başlamaz.
            stopped.HandleBasicCancelOk(ConsumerTag);
            stopped.HandleModelShutdown(stopped.Model, ChannelClosedByClient);
            Thread.Sleep(ShutdownDelayMs(kind) + 2000);

            Assert.Equal(0, connections.Count("consumer:IConnection.CreateModel"));
            Assert.Equal(1, connections.Count("consumer:IDisposable.Dispose"));
            Assert.False(consumer.ConsumerListening);
            Assert.False(Flag(consumer, "_isShutdowning"));
        }

        // Otomatik ack'te teslim edilmiş mesaj kuyruğa dönmez; durdurma beklerken işlenmeye devam eder.
        [Theory]
        [MemberData(nameof(ConsumerKinds))]
        public void Stop_AutoAckConsumer_HandlesDeliveredMessagesWhileWaiting(string kind)
        {
            var connections = new FakeConnections();
            ITestConsumer consumer = Start(kind, autoAck: true);
            EventingBasicConsumer stopped = CurrentConsumer(consumer);
            int handled = 0;
            consumer.Handler = e => Interlocked.Increment(ref handled);

            Task stop = ((IConsumer)consumer).StopConsume();
            Thread.Sleep(2000);
            Rig.Deliver(stopped, 1);
            stop.Wait();
            Rig.Deliver(stopped, 2);

            Assert.Equal(1, handled);
            Assert.Equal(1, connections.Count("consumer:IModel.BasicCancel"));
        }

        // Consumer yeniden bağlanma döngüsündeyken (dinlemiyorken) durdurulursa broker geri gelince kendiliğinden başlamaz.
        [Theory]
        [MemberData(nameof(ConsumerKinds))]
        public void Stop_WhileReconnecting_PreventsRestart(string kind)
        {
            var connections = new FakeConnections();
            BrokerDown(connections);
            ITestConsumer consumer = Create(kind);
            consumer.StartConsume().Wait();
            Thread.Sleep(1000);
            Assert.False(consumer.ConsumerListening);

            var watch = Stopwatch.StartNew();
            ((IConsumer)consumer).StopConsume().Wait();
            watch.Stop();
            BrokerUp(connections);
            Thread.Sleep(2 * ShutdownDelayMs(kind) + 3000);

            Assert.InRange(watch.ElapsedMilliseconds, 0, 2000);
            Assert.Equal(0, connections.Count("consumer:IConnection.CreateModel"));
            Assert.False(consumer.ConsumerListening);
            Assert.False(Flag(consumer, "_isShutdowning"));
        }

        // ChangePrefetchCount consumer'ı durdurup yeniden başlatır: her çağrıda eski kanal kapanır, yenisi açılır;
        // sonrasında kanal koparsa consumer yeniden bağlanır.
        [Fact]
        public void ChangePrefetchCount_ClosesReplacedChannel_AndConsumerStillReconnects()
        {
            const string kind = "BasicConsumer<T>";
            var connections = new FakeConnections();
            var consumer = (TypedConsumer)Start(kind);
            connections.Clear();

            for (int call = 1; call <= 2; call++)
            {
                EventingBasicConsumer replaced = CurrentConsumer(consumer);
                ushort prefetchCount = (ushort)(call + 1);
                var watch = Stopwatch.StartNew();
                Task change = Task.Run(() => consumer.ChangePrefetchCount(prefetchCount));
                Thread.Sleep(2000);
                // Broker'ın iptal onayı, durdurma beklerken gelir.
                replaced.HandleBasicCancelOk(ConsumerTag);
                change.Wait();
                watch.Stop();
                CurrentConsumer(consumer).HandleBasicConsumeOk(ConsumerTag);
                replaced.HandleModelShutdown(replaced.Model, ChannelClosedByClient);
                // Durdurmanın sinyalleri bir kapatma başlatsaydı bu sürede yeni consumer'ı bozardı.
                Thread.Sleep(ShutdownDelayMs(kind) + 1500);

                Assert.InRange(watch.ElapsedMilliseconds, 14000, 20000);
                Assert.Equal(call, connections.Count("consumer:IConnection.CreateModel"));
                Assert.Equal(call, connections.Count("consumer:IDisposable.Dispose"));
                Assert.True(consumer.ConsumerListening);
                Assert.False(Flag(consumer, "_isShutdowning"));
                Assert.NotSame(replaced, CurrentConsumer(consumer));
            }

            EventingBasicConsumer current = CurrentConsumer(consumer);
            current.HandleModelShutdown(current.Model, ChannelError);
            Thread.Sleep(ShutdownDelayMs(kind) + 2500);

            Assert.Equal(3, connections.Count("consumer:IConnection.CreateModel"));
            Assert.Equal(3, connections.Count("consumer:IDisposable.Dispose"));
            Assert.True(consumer.ConsumerListening);
            Assert.NotSame(current, CurrentConsumer(consumer));
        }

        // Durdurulup yeniden başlatılan consumer, kanalı koparsa yeniden bağlanır.
        [Fact]
        public void StartAfterStop_ConsumerReconnects_WhenChannelCloses()
        {
            const string kind = "BasicRawConsumer";
            var connections = new FakeConnections();
            ITestConsumer consumer = Start(kind);
            ((IConsumer)consumer).StopConsume().Wait();
            consumer.StartConsume().Wait();
            Assert.True(consumer.ConsumerListening);
            connections.Clear();

            EventingBasicConsumer current = CurrentConsumer(consumer);
            current.HandleModelShutdown(current.Model, ChannelError);
            Thread.Sleep(ShutdownDelayMs(kind) + 2500);

            Assert.Equal(1, connections.Count("consumer:IConnection.CreateModel"));
            Assert.True(consumer.ConsumerListening);
            Assert.NotSame(current, CurrentConsumer(consumer));
        }

        // Kapatma döngüsü beklerken consumer açıkça başlatılırsa döngü bittiğinde çalışan consumer'ı kapatmaz, üstüne ikinci kanal açmaz.
        [Theory]
        [MemberData(nameof(ConsumerKinds))]
        public void ShutdownCycle_DoesNotTouchConsumerStartedMeanwhile(string kind)
        {
            var connections = new FakeConnections();
            BrokerDown(connections);
            ITestConsumer consumer = Create(kind);
            consumer.StartConsume().Wait();
            Thread.Sleep(1500);

            BrokerUp(connections);
            consumer.StartConsume().Wait();
            EventingBasicConsumer started = CurrentConsumer(consumer);
            started.HandleBasicConsumeOk(ConsumerTag);
            Assert.True(consumer.ConsumerListening);
            Thread.Sleep(ShutdownDelayMs(kind) + 2000);

            Assert.Equal(1, connections.Count("consumer:IConnection.CreateModel"));
            Assert.Equal(0, connections.Count("consumer:IDisposable.Dispose"));
            Assert.True(consumer.ConsumerListening);
            Assert.Same(started, CurrentConsumer(consumer));
            Assert.False(Flag(consumer, "_isShutdowning"));
        }

        // Önceki başlatmadan açık kalmış kanal, yenisi açılmadan kapatılır.
        [Theory]
        [MemberData(nameof(ConsumerKinds))]
        public void Start_ClosesLeftoverChannel_BeforeOpeningNewOne(string kind)
        {
            var connections = new FakeConnections();
            ITestConsumer consumer = Create(kind);
            IModel leftover = connections.Consumer.CreateModel();
            LibraryType(consumer).GetField("_rabbitMqChannel", Private).SetValue(consumer, leftover);
            connections.Clear();

            consumer.StartConsume().Wait();

            Assert.Equal(1, connections.Count("consumer:IConnection.CreateModel"));
            Assert.Equal(1, connections.Count("consumer:IDisposable.Dispose"));
            Assert.True(connections.IndexOf("consumer:IDisposable.Dispose") < connections.IndexOf("consumer:IConnection.CreateModel"));
            Assert.True(consumer.ConsumerListening);
        }

        // Kanal yokken (hiç başlatılmamış ya da yeniden bağlanırken) prefetch değişikliği hata vermez; değer saklanır.
        [Fact]
        public void RawConsumer_ChangePrefetchCount_DoesNotThrow_WhenThereIsNoChannel()
        {
            var consumer = new RawConsumer();

            consumer.ChangePrefetchCount(5);

            Assert.Equal(5, consumer.PrefectCount);
        }
    }
}
