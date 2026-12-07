using DMicroservices.RabbitMq.Base;
using DMicroservices.RabbitMq.Consumer;
using DMicroservices.RabbitMq.Model;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using Xunit;

namespace DMicroservices.RabbitMq.UnitTests
{
    // Testler RabbitMqConnection singleton'ını ve ortam değişkenlerini paylaşır; aynı anda koşmazlar.
    [CollectionDefinition("RabbitMq", DisableParallelization = true)]
    public class RabbitMqCollection
    {
    }

    public abstract class RabbitMqTestBase
    {
        protected const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

        static RabbitMqTestBase()
        {
            // Testler hiçbir koşulda gerçek bir broker'a bağlanmasın.
            Environment.SetEnvironmentVariable("RABBITMQ_URI", null);
        }

        public static IEnumerable<object[]> ConsumerKinds => new[]
        {
            new object[] { "BasicConsumer<T>" },
            new object[] { "BasicRawConsumer" }
        };

        protected static ITestConsumer Create(string kind)
        {
            return kind == "BasicConsumer<T>" ? new TypedConsumer() : (ITestConsumer)new RawConsumer();
        }

        protected static Type LibraryType(object consumer) => consumer.GetType().BaseType;

        protected static EventingBasicConsumer CurrentConsumer(object consumer)
        {
            return (EventingBasicConsumer)LibraryType(consumer).GetField("_eventingBasicConsumer", Private).GetValue(consumer);
        }
    }

    // IModel yerine geçen sahte kanal: yalnızca IsOpen, BasicAck ve BasicNack'i kaydeder.
    public class FakeChannel : DispatchProxy
    {
        public volatile bool Open = true;
        public readonly ConcurrentQueue<string> Calls = new ConcurrentQueue<string>();

        protected override object Invoke(MethodInfo targetMethod, object[] args)
        {
            switch (targetMethod.Name)
            {
                case "get_IsOpen":
                    return Open;
                case "get_IsClosed":
                    return !Open;
                case "BasicAck":
                    if (!Open)
                    {
                        Calls.Enqueue($"ack-on-closed({args[0]})");
                        throw new AlreadyClosedException(new ShutdownEventArgs(ShutdownInitiator.Peer, 406, "closed"));
                    }
                    Calls.Enqueue($"ack({args[0]},{args[1].ToString().ToLowerInvariant()})");
                    return null;
                case "BasicNack":
                    if (!Open)
                    {
                        Calls.Enqueue($"nack-on-closed({args[0]})");
                        throw new AlreadyClosedException(new ShutdownEventArgs(ShutdownInitiator.Peer, 406, "closed"));
                    }
                    Calls.Enqueue($"nack({args[0]})");
                    return null;
                default:
                    if (targetMethod.ReturnType == typeof(void))
                        return null;
                    return targetMethod.ReturnType.IsValueType ? Activator.CreateInstance(targetMethod.ReturnType) : null;
            }
        }

        public string Dump() => "[" + string.Join(", ", Calls) + "]";
    }

    // IConnection / IModel / IBasicProperties / IBasicPublishBatch yerine geçen sahte nesne.
    // Çağrıları "<bağlantı>:<arayüz>.<metot>" biçiminde kaydeder; broker'a bağlanmaz.
    public class AutoFake : DispatchProxy
    {
        public string Owner;
        public List<string> Log;
        public volatile bool Open = true;

        // "<arayüz>.<metot>" -> kaç çağrı daha TimeoutException fırlatsın
        public Dictionary<string, int> FailCounts;

        protected override object Invoke(MethodInfo targetMethod, object[] args)
        {
            if (targetMethod.Name == "get_IsOpen")
                return Open;

            string key = $"{targetMethod.DeclaringType.Name}.{targetMethod.Name}";
            lock (Log)
            {
                Log.Add($"{Owner}:{key}");
                if (FailCounts != null && FailCounts.TryGetValue(key, out int left) && left > 0)
                {
                    FailCounts[key] = left - 1;
                    throw new TimeoutException("fake: " + key);
                }
            }

            Type returnType = targetMethod.ReturnType;
            if (returnType == typeof(void))
                return null;

            if (returnType.IsInterface && returnType.Namespace != null && returnType.Namespace.StartsWith("RabbitMQ"))
            {
                object child = typeof(DispatchProxy).GetMethod("Create").MakeGenericMethod(returnType, typeof(AutoFake)).Invoke(null, null);
                var childFake = (AutoFake)child;
                childFake.Owner = Owner;
                childFake.Log = Log;
                childFake.FailCounts = FailCounts;
                return child;
            }

            return returnType.IsValueType ? Activator.CreateInstance(returnType) : null;
        }

        public static IConnection Connection(string owner, List<string> log)
        {
            IConnection connection = DispatchProxy.Create<IConnection, AutoFake>();
            var fake = (AutoFake)(object)connection;
            fake.Owner = owner;
            fake.Log = log;
            return connection;
        }
    }

    // Sahte consumer ve publish bağlantılarıyla doldurulmuş RabbitMqConnection.
    public class FakeConnections
    {
        public readonly List<string> Log = new List<string>();
        public readonly Dictionary<string, int> ConsumerFailCounts = new Dictionary<string, int>();
        public readonly Dictionary<string, int> PublishFailCounts = new Dictionary<string, int>();
        public readonly IConnection Consumer;
        public readonly IConnection Publish;

        public FakeConnections()
        {
            Consumer = AutoFake.Connection("consumer", Log);
            Publish = AutoFake.Connection("publish", Log);
            ((AutoFake)(object)Consumer).FailCounts = ConsumerFailCounts;
            ((AutoFake)(object)Publish).FailCounts = PublishFailCounts;

            RabbitMqConnection.Instance.Connection = Consumer;
            var connectionList = (IDictionary)typeof(RabbitMqConnection)
                .GetProperty("ConnectionList", BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(RabbitMqConnection.Instance);
            connectionList[ConnectionType.PUBLISH] = Publish;
        }

        public bool PublishOpen
        {
            set => ((AutoFake)(object)Publish).Open = value;
        }

        public int Count(string entry)
        {
            lock (Log)
                return Log.Count(l => l == entry);
        }

        public int CountPrefix(string prefix)
        {
            lock (Log)
                return Log.Count(l => l.StartsWith(prefix));
        }

        // Çağrının kayıttaki ilk sırası; yoksa -1.
        public int IndexOf(string entry)
        {
            lock (Log)
                return Log.IndexOf(entry);
        }

        public void Clear()
        {
            lock (Log)
                Log.Clear();
        }
    }

    public class Msg
    {
        public int Id { get; set; }
    }

    public interface ITestConsumer
    {
        Action<BasicDeliverEventArgs> Handler { get; set; }
        bool ConsumerListening { get; set; }
        bool AutoAckValue { get; set; }
        void Ack(ulong deliveryTag, bool multiple);
        System.Threading.Tasks.Task StartConsume();
    }

    [ListenQueue("unit-test-typed")]
    public class TypedConsumer : BasicConsumer<Msg>, ITestConsumer
    {
        public bool AutoAckValue { get; set; }
        public override bool AutoAck => AutoAckValue;
        public Action<BasicDeliverEventArgs> Handler { get; set; } = e => { };
        public override Action<Msg, BasicDeliverEventArgs> DataReceivedAction => (m, e) => Handler(e);
        public void Ack(ulong deliveryTag, bool multiple) => BasicAck(deliveryTag, multiple);
    }

    [ListenQueue("unit-test-raw")]
    public class RawConsumer : BasicRawConsumer, ITestConsumer
    {
        public bool AutoAckValue { get; set; }
        public override bool AutoAck => AutoAckValue;
        public Action<BasicDeliverEventArgs> Handler { get; set; } = e => { };
        public override Action<object, BasicDeliverEventArgs> DataReceivedAction => (o, e) => Handler(e);
        public void Ack(ulong deliveryTag, bool multiple) => BasicAck(deliveryTag, multiple);
    }

    // Bir consumer, iki sahte kanal (A eski, B yeni) ve her kanal için kütüphanenin yaptığı gibi bağlanmış birer EventingBasicConsumer.
    public class Rig
    {
        public readonly ITestConsumer Consumer;
        public readonly IModel A, B;
        public readonly FakeChannel FA, FB;
        public readonly EventingBasicConsumer ConsumerA, ConsumerB;

        private readonly Type _libraryType;

        public Rig(ITestConsumer consumer)
        {
            Consumer = consumer;
            _libraryType = consumer.GetType().BaseType;
            A = DispatchProxy.Create<IModel, FakeChannel>();
            B = DispatchProxy.Create<IModel, FakeChannel>();
            FA = (FakeChannel)(object)A;
            FB = (FakeChannel)(object)B;
            ConsumerA = Attach(A);
            ConsumerB = Attach(B);
            SetCurrent(A, ConsumerA);
        }

        // Kütüphanenin StartConsume'da yaptığı bağlamanın aynısı: EventingBasicConsumer.Received -> DocumentConsumerOnReceived
        private EventingBasicConsumer Attach(IModel channel)
        {
            var eventingConsumer = new EventingBasicConsumer(channel);
            MethodInfo onReceived = _libraryType.GetMethod("DocumentConsumerOnReceived", BindingFlags.Instance | BindingFlags.NonPublic);
            eventingConsumer.Received += (EventHandler<BasicDeliverEventArgs>)Delegate.CreateDelegate(typeof(EventHandler<BasicDeliverEventArgs>), Consumer, onReceived);
            return eventingConsumer;
        }

        // Consumer'ın "güncel kanal" alanlarını ayarlar (yeniden başlatmadan sonraki durum).
        public void SetCurrent(IModel channel, EventingBasicConsumer eventingConsumer)
        {
            _libraryType.GetField("_rabbitMqChannel", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(Consumer, channel);
            _libraryType.GetField("_eventingBasicConsumer", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(Consumer, eventingConsumer);
        }

        // Kanal değişimi: eski kanal kapandı, consumer yeni kanalla yeniden başladı.
        public void SwitchToB()
        {
            FA.Open = false;
            SetCurrent(B, ConsumerB);
        }

        public static void Deliver(EventingBasicConsumer from, ulong deliveryTag)
        {
            from.HandleBasicDeliver("amq.ctag-test", deliveryTag, false, "", "q", null, Encoding.UTF8.GetBytes("{\"Id\":1}"));
        }
    }
}
