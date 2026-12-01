using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using System.Reflection;
using System.Threading;
using Xunit;

namespace DMicroservices.RabbitMq.UnitTests
{
    // Kanal kapanışında tek kapatma ve tek yeniden başlatma olur.
    // Consumer'lar sahte bir consumer bağlantısıyla başlatılır; yeniden başlatma sayısı o bağlantıda açılan kanal sayısıyla ölçülür.
    // Testler kütüphanenin beklemelerini (BasicConsumer<T> 10 sn, BasicRawConsumer 3 sn) beklediği için yavaştır.
    [Collection("RabbitMq")]
    public class ConsumerRestartTests : RabbitMqTestBase
    {
        private static readonly ShutdownEventArgs ChannelError = new ShutdownEventArgs(ShutdownInitiator.Peer, 406, "test");

        private static int ShutdownDelayMs(string kind) => kind == "BasicConsumer<T>" ? 10000 : 3000;

        private static ITestConsumer Start(string kind)
        {
            ITestConsumer consumer = Create(kind);
            consumer.StartConsume().Wait();
            return consumer;
        }

        // Kapatma metodunu doğrudan çağırır.
        private static void Shutdown(object consumer, EventingBasicConsumer signalConsumer)
        {
            LibraryType(consumer).GetMethod("RabbitMqChannelShutdown", Private).Invoke(consumer, new object[] { signalConsumer });
        }

        // OnCancel, ConsumerCancelled olayıyla kapatma metodunu yeniden tetikler; kapatma kendini zincirleme başlatmamalı.
        [Fact]
        public void RawConsumer_RestartsOnce_WhenChannelCloses()
        {
            var connections = new FakeConnections();
            ITestConsumer consumer = Start("BasicRawConsumer");
            EventingBasicConsumer old = CurrentConsumer(consumer);
            connections.Clear();

            old.HandleModelShutdown(old.Model, ChannelError);
            Thread.Sleep(9000);

            Assert.Equal(1, connections.Count("consumer:IConnection.CreateModel"));
            Assert.Equal(1, connections.Count("consumer:IDisposable.Dispose"));
            Assert.True(consumer.ConsumerListening);
            Assert.NotSame(old, CurrentConsumer(consumer));
        }

        // İki sinyal de "devam eden kapatma var mı" denetimini aynı anda geçer (kilit test tarafından tutulur, sonra bırakılır).
        [Theory]
        [MemberData(nameof(ConsumerKinds))]
        public void SimultaneousSignalsForSameChannelClose_RestartOnce(string kind)
        {
            var connections = new FakeConnections();
            ITestConsumer consumer = Start(kind);
            EventingBasicConsumer signalConsumer = CurrentConsumer(consumer);
            object gate = LibraryType(consumer).GetField("_shutdownChangeLockObject", Private).GetValue(consumer);
            connections.Clear();

            Monitor.Enter(gate);
            var first = new Thread(() => Shutdown(consumer, signalConsumer)) { IsBackground = true };
            var second = new Thread(() => Shutdown(consumer, signalConsumer)) { IsBackground = true };
            first.Start();
            second.Start();
            Thread.Sleep(500);
            Monitor.Exit(gate);
            Thread.Sleep(2 * ShutdownDelayMs(kind) + 3000);

            Assert.Equal(1, connections.Count("consumer:IConnection.CreateModel"));
            Assert.Equal(1, connections.Count("consumer:IDisposable.Dispose"));
        }

        // İstemcinin consumer'a bildirimi (ConsumerCancelled), kapatma bitip consumer yeniden başladıktan sonra bir daha gelir.
        [Theory]
        [MemberData(nameof(ConsumerKinds))]
        public void LateSignalFromAlreadyShutDownConsumer_DoesNotRestartAgain(string kind)
        {
            var connections = new FakeConnections();
            ITestConsumer consumer = Start(kind);
            EventingBasicConsumer old = CurrentConsumer(consumer);
            connections.Clear();

            old.HandleModelShutdown(old.Model, ChannelError);
            Thread.Sleep(ShutdownDelayMs(kind) + 1500);
            Assert.Equal(1, connections.Count("consumer:IConnection.CreateModel"));

            old.HandleModelShutdown(old.Model, ChannelError);
            Thread.Sleep(ShutdownDelayMs(kind) + 2500);

            Assert.Equal(1, connections.Count("consumer:IConnection.CreateModel"));
            Assert.Equal(1, connections.Count("consumer:IDisposable.Dispose"));
            Assert.True(consumer.ConsumerListening);
        }
    }
}
