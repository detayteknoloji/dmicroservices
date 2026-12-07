using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace DMicroservices.RabbitMq.UnitTests
{
    // BasicAck yardımcısı ve kütüphanenin BasicNack'i, mesajı teslim eden kanala gider.
    // A: mesajı teslim eden (eski) kanal, B: consumer yeniden başladıktan sonraki (yeni) kanal.
    [Collection("RabbitMq")]
    public class AckChannelTests : RabbitMqTestBase
    {
        [Theory]
        [MemberData(nameof(ConsumerKinds))]
        public void Ack_GoesToDeliveringChannel(string kind)
        {
            var rig = new Rig(Create(kind));
            rig.Consumer.Handler = e => rig.Consumer.Ack(e.DeliveryTag, false);

            Rig.Deliver(rig.ConsumerA, 1);

            Assert.Equal("[ack(1,false)]", rig.FA.Dump());
            Assert.Equal("[]", rig.FB.Dump());
        }

        [Theory]
        [MemberData(nameof(ConsumerKinds))]
        public void Ack_IsSkipped_WhenDeliveringChannelClosedAndConsumerRestarted(string kind)
        {
            var rig = new Rig(Create(kind));
            rig.Consumer.Handler = e =>
            {
                rig.SwitchToB();
                rig.Consumer.Ack(e.DeliveryTag, false);
            };

            Rig.Deliver(rig.ConsumerA, 2);

            Assert.Equal("[]", rig.FA.Dump());
            Assert.Equal("[]", rig.FB.Dump());
        }

        [Theory]
        [MemberData(nameof(ConsumerKinds))]
        public void Ack_FollowsDeliveringChannel_WhenCurrentChannelChanged(string kind)
        {
            var rig = new Rig(Create(kind));
            rig.Consumer.Handler = e =>
            {
                rig.SetCurrent(rig.B, rig.ConsumerB);
                rig.Consumer.Ack(e.DeliveryTag, false);
            };

            Rig.Deliver(rig.ConsumerA, 3);

            Assert.Equal("[ack(3,false)]", rig.FA.Dump());
            Assert.Equal("[]", rig.FB.Dump());
        }

        [Theory]
        [MemberData(nameof(ConsumerKinds))]
        public void Ack_AfterAwaitInAsyncVoidCallback_IsSkipped_WhenChannelChanged(string kind)
        {
            var rig = new Rig(Create(kind));
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var done = new ManualResetEventSlim(false);
            int ackThread = -1;
            rig.Consumer.Handler = async e =>
            {
                await gate.Task;
                ackThread = Thread.CurrentThread.ManagedThreadId;
                try { rig.Consumer.Ack(e.DeliveryTag, false); } catch { }
                done.Set();
            };

            Rig.Deliver(rig.ConsumerA, 4);
            rig.SwitchToB();
            gate.SetResult(true);

            Assert.True(done.Wait(TimeSpan.FromSeconds(10)));
            Assert.NotEqual(Thread.CurrentThread.ManagedThreadId, ackThread);
            Assert.Equal("[]", rig.FA.Dump());
            Assert.Equal("[]", rig.FB.Dump());
        }

        [Theory]
        [MemberData(nameof(ConsumerKinds))]
        public void Ack_AfterAwaitInAsyncVoidCallback_GoesToDeliveringChannel(string kind)
        {
            var rig = new Rig(Create(kind));
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var done = new ManualResetEventSlim(false);
            int ackThread = -1;
            rig.Consumer.Handler = async e =>
            {
                await gate.Task;
                ackThread = Thread.CurrentThread.ManagedThreadId;
                try { rig.Consumer.Ack(e.DeliveryTag, false); } catch { }
                done.Set();
            };

            Rig.Deliver(rig.ConsumerA, 5);
            rig.SetCurrent(rig.B, rig.ConsumerB);
            gate.SetResult(true);

            Assert.True(done.Wait(TimeSpan.FromSeconds(10)));
            Assert.NotEqual(Thread.CurrentThread.ManagedThreadId, ackThread);
            Assert.Equal("[ack(5,false)]", rig.FA.Dump());
            Assert.Equal("[]", rig.FB.Dump());
        }

        [Theory]
        [MemberData(nameof(ConsumerKinds))]
        public void Ack_FromTaskStartedInCallback_IsSkipped_WhenChannelChanged(string kind)
        {
            var rig = new Rig(Create(kind));
            var gate = new ManualResetEventSlim(false);
            var done = new ManualResetEventSlim(false);
            rig.Consumer.Handler = e =>
            {
                Task.Run(() =>
                {
                    gate.Wait();
                    try { rig.Consumer.Ack(e.DeliveryTag, false); } catch { }
                    done.Set();
                });
            };

            Rig.Deliver(rig.ConsumerA, 6);
            rig.SwitchToB();
            gate.Set();

            Assert.True(done.Wait(TimeSpan.FromSeconds(10)));
            Assert.Equal("[]", rig.FA.Dump());
            Assert.Equal("[]", rig.FB.Dump());
        }

        [Theory]
        [MemberData(nameof(ConsumerKinds))]
        public void Nack_GoesToDeliveringChannel_WhenCallbackThrows(string kind)
        {
            var rig = new Rig(Create(kind));
            rig.Consumer.Handler = e => throw new InvalidOperationException("test");

            Rig.Deliver(rig.ConsumerA, 7);

            Assert.Equal("[nack(7)]", rig.FA.Dump());
            Assert.Equal("[]", rig.FB.Dump());
        }

        [Theory]
        [MemberData(nameof(ConsumerKinds))]
        public void Nack_IsSkipped_WhenCallbackThrowsAfterChannelChanged(string kind)
        {
            var rig = new Rig(Create(kind));
            rig.Consumer.Handler = e =>
            {
                rig.SwitchToB();
                throw new InvalidOperationException("test");
            };

            Rig.Deliver(rig.ConsumerA, 8);

            Assert.Equal("[]", rig.FA.Dump());
            Assert.Equal("[]", rig.FB.Dump());
        }

        // Handler mesajı ack'ledikten sonra exception kütüphaneye kaçarsa aynı mesaja nack atılmaz.
        // Broker ack'lenmiş mesaja gelen nack'te kanalı "406 unknown delivery tag" ile kapatır.
        [Theory]
        [MemberData(nameof(ConsumerKinds))]
        public void Nack_IsSkipped_WhenCallbackThrowsAfterAck(string kind)
        {
            var rig = new Rig(Create(kind));
            rig.Consumer.Handler = e =>
            {
                rig.Consumer.Ack(e.DeliveryTag, false);
                throw new InvalidOperationException("test");
            };

            Rig.Deliver(rig.ConsumerA, 20);

            Assert.Equal("[ack(20,false)]", rig.FA.Dump());
            Assert.Equal("[]", rig.FB.Dump());
        }

        [Theory]
        [MemberData(nameof(ConsumerKinds))]
        public void SecondAck_ForSameMessage_IsSkipped(string kind)
        {
            var rig = new Rig(Create(kind));
            rig.Consumer.Handler = e =>
            {
                rig.Consumer.Ack(e.DeliveryTag, false);
                rig.Consumer.Ack(e.DeliveryTag, false);
            };

            Rig.Deliver(rig.ConsumerA, 21);

            Assert.Equal("[ack(21,false)]", rig.FA.Dump());
        }

        // Callback exception atıp mesaj nack'lendikten sonra, callback'in başlattığı task aynı mesajı ack'lerse ack atılmaz.
        [Theory]
        [MemberData(nameof(ConsumerKinds))]
        public void Ack_IsSkipped_WhenMessageWasAlreadyNacked(string kind)
        {
            var rig = new Rig(Create(kind));
            var gate = new ManualResetEventSlim(false);
            var done = new ManualResetEventSlim(false);
            rig.Consumer.Handler = e =>
            {
                Task.Run(() =>
                {
                    gate.Wait();
                    try { rig.Consumer.Ack(e.DeliveryTag, false); } catch { }
                    done.Set();
                });
                throw new InvalidOperationException("test");
            };

            Rig.Deliver(rig.ConsumerA, 30);
            gate.Set();

            Assert.True(done.Wait(TimeSpan.FromSeconds(10)));
            Assert.Equal("[nack(30)]", rig.FA.Dump());
        }

        // Aynı mesaja aynı anda gelen ack'lerden yalnız biri gider.
        [Theory]
        [MemberData(nameof(ConsumerKinds))]
        public void ConcurrentAcks_ForSameMessage_SendOnlyOne(string kind)
        {
            var rig = new Rig(Create(kind));
            rig.Consumer.Handler = e =>
            {
                var start = new ManualResetEventSlim(false);
                Task[] acks = Enumerable.Range(0, 8).Select(i => Task.Run(() =>
                {
                    start.Wait();
                    rig.Consumer.Ack(e.DeliveryTag, false);
                })).ToArray();
                start.Set();
                Task.WaitAll(acks);
            };

            Rig.Deliver(rig.ConsumerA, 31);

            Assert.Equal("[ack(31,false)]", rig.FA.Dump());
        }

        // Aynı mesaja callback içinden gelen ikinci ack, bu arada kanal yenilenmiş olsa da yeni kanala gitmez.
        [Theory]
        [MemberData(nameof(ConsumerKinds))]
        public void SecondAck_InsideCallback_IsSkipped_WhenCurrentChannelChanged(string kind)
        {
            var rig = new Rig(Create(kind));
            rig.Consumer.Handler = e =>
            {
                rig.Consumer.Ack(e.DeliveryTag, false);
                rig.SetCurrent(rig.B, rig.ConsumerB);
                rig.Consumer.Ack(e.DeliveryTag, false);
            };

            Rig.Deliver(rig.ConsumerA, 32);

            Assert.Equal("[ack(32,false)]", rig.FA.Dump());
            Assert.Equal("[]", rig.FB.Dump());
        }

        // Callback bittikten sonra, callback'in başlattığı task aynı kanaldaki aynı mesajı yeniden ack'lerse ack atılmaz.
        [Theory]
        [MemberData(nameof(ConsumerKinds))]
        public void SecondAck_FromTaskAfterCallbackReturned_IsSkipped_OnSameChannel(string kind)
        {
            var rig = new Rig(Create(kind));
            var gate = new ManualResetEventSlim(false);
            var done = new ManualResetEventSlim(false);
            rig.Consumer.Handler = e =>
            {
                rig.Consumer.Ack(e.DeliveryTag, false);
                Task.Run(() =>
                {
                    gate.Wait();
                    try { rig.Consumer.Ack(e.DeliveryTag, false); } catch { }
                    done.Set();
                });
            };

            Rig.Deliver(rig.ConsumerA, 33);
            gate.Set();

            Assert.True(done.Wait(TimeSpan.FromSeconds(10)));
            Assert.Equal("[ack(33,false)]", rig.FA.Dump());
        }

        // Otomatik ack'li consumer'da mesaj teslimde ack'lenmiştir; ack de nack de atılmaz.
        [Theory]
        [MemberData(nameof(ConsumerKinds))]
        public void Nack_IsSkipped_ForAutoAckConsumer_WhenCallbackThrows(string kind)
        {
            ITestConsumer consumer = Create(kind);
            consumer.AutoAckValue = true;
            var rig = new Rig(consumer);
            rig.Consumer.Handler = e => throw new InvalidOperationException("test");

            Rig.Deliver(rig.ConsumerA, 22);

            Assert.Equal("[]", rig.FA.Dump());
        }

        [Theory]
        [MemberData(nameof(ConsumerKinds))]
        public void Ack_IsSkipped_ForAutoAckConsumer(string kind)
        {
            ITestConsumer consumer = Create(kind);
            consumer.AutoAckValue = true;
            var rig = new Rig(consumer);
            rig.Consumer.Handler = e => rig.Consumer.Ack(e.DeliveryTag, false);

            Rig.Deliver(rig.ConsumerA, 23);

            Assert.Equal("[]", rig.FA.Dump());
        }

        [Theory]
        [MemberData(nameof(ConsumerKinds))]
        public void Ack_OutsideCallback_GoesToCurrentChannel(string kind)
        {
            var rig = new Rig(Create(kind));
            rig.SetCurrent(rig.B, rig.ConsumerB);

            rig.Consumer.Ack(9, false);

            Assert.Equal("[]", rig.FA.Dump());
            Assert.Equal("[ack(9,false)]", rig.FB.Dump());
        }

        [Theory]
        [MemberData(nameof(ConsumerKinds))]
        public void Ack_OutsideCallback_IsSkipped_WhenNoCurrentChannel(string kind)
        {
            var rig = new Rig(Create(kind));
            rig.SetCurrent(null, null);

            rig.Consumer.Ack(10, false);

            Assert.Equal("[]", rig.FA.Dump());
            Assert.Equal("[]", rig.FB.Dump());
        }

        [Theory]
        [MemberData(nameof(ConsumerKinds))]
        public void Ack_OutsideCallback_IsSkipped_WhenCurrentChannelClosed(string kind)
        {
            var rig = new Rig(Create(kind));
            rig.SetCurrent(rig.B, rig.ConsumerB);
            rig.FB.Open = false;

            rig.Consumer.Ack(11, false);

            Assert.Equal("[]", rig.FA.Dump());
            Assert.Equal("[]", rig.FB.Dump());
        }

        [Theory]
        [MemberData(nameof(ConsumerKinds))]
        public void Ack_Multiple_IsPassedToDeliveringChannel(string kind)
        {
            var rig = new Rig(Create(kind));
            rig.Consumer.Handler = e => rig.Consumer.Ack(e.DeliveryTag, true);

            Rig.Deliver(rig.ConsumerA, 12);

            Assert.Equal("[ack(12,true)]", rig.FA.Dump());
            Assert.Equal("[]", rig.FB.Dump());
        }

        // Canlıdaki 406'nın kaynağı: eski kanalın callback'i, yeni kanalda aynı numaralı tag açıkken ack atar.
        [Theory]
        [MemberData(nameof(ConsumerKinds))]
        public void NewChannel_ReceivesOnlyItsOwnAck_WhenOldAndNewChannelHaveSameTag(string kind)
        {
            var rig = new Rig(Create(kind));
            var oldCallbackStarted = new ManualResetEventSlim(false);
            var releaseOld = new ManualResetEventSlim(false);
            rig.Consumer.Handler = e =>
            {
                if (Thread.CurrentThread.Name == "old")
                {
                    oldCallbackStarted.Set();
                    releaseOld.Wait();
                }
                try { rig.Consumer.Ack(e.DeliveryTag, false); } catch { }
            };

            var oldThread = new Thread(() => Rig.Deliver(rig.ConsumerA, 5)) { Name = "old" };
            oldThread.Start();
            oldCallbackStarted.Wait();
            rig.SwitchToB();
            var newThread = new Thread(() => Rig.Deliver(rig.ConsumerB, 5)) { Name = "new" };
            newThread.Start();
            newThread.Join();
            releaseOld.Set();
            oldThread.Join();

            Assert.Equal("[]", rig.FA.Dump());
            Assert.Equal("[ack(5,false)]", rig.FB.Dump());
        }

        [Theory]
        [MemberData(nameof(ConsumerKinds))]
        public void DeliveryChannel_DoesNotLeak_AfterCallbackReturns(string kind)
        {
            var rig = new Rig(Create(kind));
            rig.Consumer.Handler = e => rig.Consumer.Ack(e.DeliveryTag, false);

            Rig.Deliver(rig.ConsumerA, 14);
            rig.SetCurrent(rig.B, rig.ConsumerB);
            rig.Consumer.Ack(15, false);

            Assert.Equal("[ack(14,false)]", rig.FA.Dump());
            Assert.Equal("[ack(15,false)]", rig.FB.Dump());
        }

        // Bir callback'te doğup sonraki mesajları da ack'leyen uzun ömürlü işçi, yeni kanalın mesajını güncel kanala ack'ler.
        [Theory]
        [MemberData(nameof(ConsumerKinds))]
        public void LongLivedWorkerStartedInOldCallback_AcksNewChannelMessagesOnCurrentChannel(string kind)
        {
            var rig = new Rig(Create(kind));
            var queue = new BlockingCollection<ulong>();
            var lastAcked = new ManualResetEventSlim(false);
            bool workerStarted = false;
            rig.Consumer.Handler = e =>
            {
                if (!workerStarted)
                {
                    workerStarted = true;
                    Task.Run(() =>
                    {
                        foreach (ulong tag in queue.GetConsumingEnumerable())
                        {
                            try { rig.Consumer.Ack(tag, false); } catch { }
                            if (tag == 7)
                                lastAcked.Set();
                        }
                    });
                }
                queue.Add(e.DeliveryTag);
            };

            Rig.Deliver(rig.ConsumerA, 1);
            Assert.True(SpinWait.SpinUntil(() => rig.FA.Calls.Count == 1, TimeSpan.FromSeconds(10)));
            rig.SwitchToB();
            Rig.Deliver(rig.ConsumerB, 7);
            Assert.True(lastAcked.Wait(TimeSpan.FromSeconds(10)));
            queue.CompleteAdding();

            Assert.Equal("[ack(1,false)]", rig.FA.Dump());
            Assert.Equal("[ack(7,false)]", rig.FB.Dump());
        }

        // DeliveryTag her kanalda 1'den başlar: yeni kanalın mesajı, işçiyi başlatan eski mesajla aynı numarayı taşısa da ack'i yeni kanala gider.
        [Theory]
        [MemberData(nameof(ConsumerKinds))]
        public void LongLivedWorkerStartedInOldCallback_AcksSameNumberedMessageOfNewChannel(string kind)
        {
            var rig = new Rig(Create(kind));
            var queue = new BlockingCollection<ulong>();
            var acked = new SemaphoreSlim(0);
            bool workerStarted = false;
            rig.Consumer.Handler = e =>
            {
                if (!workerStarted)
                {
                    workerStarted = true;
                    Task.Run(() =>
                    {
                        foreach (ulong tag in queue.GetConsumingEnumerable())
                        {
                            try { rig.Consumer.Ack(tag, false); } catch { }
                            acked.Release();
                        }
                    });
                }
                queue.Add(e.DeliveryTag);
            };

            Rig.Deliver(rig.ConsumerA, 1);
            Assert.True(acked.Wait(TimeSpan.FromSeconds(10)));
            rig.SwitchToB();
            Rig.Deliver(rig.ConsumerB, 1);
            Assert.True(acked.Wait(TimeSpan.FromSeconds(10)));
            queue.CompleteAdding();

            Assert.Equal("[ack(1,false)]", rig.FA.Dump());
            Assert.Equal("[ack(1,false)]", rig.FB.Dump());
        }
    }
}
