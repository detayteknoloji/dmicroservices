// RabbitMQ entegrasyon senaryoları: gerçek DMicroservices derlemesi, geçici bir RabbitMQ broker'ına karşı çalışır.
// Run-RabbitMqIntegration.ps1 broker'ı Docker ile kurar, bu uygulamayı .NET 5 container'ında koşturur ve ortamı temizler.
// S1 normal akış ve bağlantılar, S2 kanal değişiminde eski ack'ler (BasicConsumer<T>), S2R aynısı (BasicRawConsumer),
// S3 consumer bağlantısı blokeyken publish, S4 publish bağlantısının broker'dan kapatılması,
// S5 broker'ın yeniden başlaması, S6 kanalın callback çalışırken kapanması,
// S7 handler'ın mesajı ack'ledikten sonra exception fırlatması ve otomatik ack'li consumer'da exception,
// S8 StopConsume ve ardından StartConsume (BasicConsumer<T>), S8R aynısı (BasicRawConsumer), S9 ChangePrefetchCount,
// S10 exchange bağlaması hata veren consumer'da kanal sızıntısı, S11 CloseConnections.
// S5'te broker'ı betik durdurup başlatır; uygulama "IT-PHASE broker-restart READY" satırıyla haber verir.
using DMicroservices.RabbitMq.Base;
using DMicroservices.RabbitMq.Consumer;
using DMicroservices.RabbitMq.Model;
using DMicroservices.RabbitMq.Producer;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DMicroservices.RabbitMq.Integration
{
    public class Msg
    {
        public int Id { get; set; }
        public string Kind { get; set; }
    }

    public static class T
    {
        public static readonly List<(string name, bool pass, string detail)> Results = new List<(string, bool, string)>();

        public static void Log(string text) => Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss.fff} {text}");

        public static void Check(string name, bool pass, string detail)
        {
            lock (Results)
                Results.Add((name, pass, detail));
            Log($"RESULT {(pass ? "PASS" : "FAIL")} {name} | {detail}");
        }

        public static bool WaitUntil(Func<bool> condition, int timeoutMs, int pollMs = 200)
        {
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < timeoutMs)
            {
                try { if (condition()) return true; } catch { }
                Thread.Sleep(pollMs);
            }
            try { return condition(); } catch { return false; }
        }
    }

    // Broker'ın management API'si: bağlantı adları, kuyruk sayıları, bağlantı kapatma.
    public static class Mgmt
    {
        public static string Vhost;
        private static readonly HttpClient Http = Create();

        // Adres ve kullanıcı bilgisi RABBITMQ_URI'den türetilir; MGMT_URI verilirse adres oradan alınır.
        private static HttpClient Create()
        {
            var amqp = new Uri(Environment.GetEnvironmentVariable("RABBITMQ_URI"));
            string address = Environment.GetEnvironmentVariable("MGMT_URI") ?? $"http://{amqp.Host}:15672";
            var client = new HttpClient { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(5) };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes(Uri.UnescapeDataString(amqp.UserInfo))));
            return client;
        }

        // Bu vhost'taki bağlantılar: (broker'daki ad, istemcinin verdiği ad)
        public static List<(string name, string clientName)> Connections()
        {
            string json = Http.GetStringAsync("/api/connections").GetAwaiter().GetResult();
            return JArray.Parse(json)
                .Where(c => (string)c["vhost"] == Vhost)
                .Select(c => ((string)c["name"], (string)c["client_properties"]?["connection_name"]))
                .ToList();
        }

        public static int CountByClientName(string clientName) => Connections().Count(c => c.clientName == clientName);

        // İstemcinin verdiği ada göre bağlantıdaki açık kanal sayısı; bağlantı ya da istatistik yoksa -1.
        public static long ChannelsByClientName(string clientName)
        {
            string json = Http.GetStringAsync("/api/connections").GetAwaiter().GetResult();
            JToken connection = JArray.Parse(json).FirstOrDefault(c => (string)c["vhost"] == Vhost && (string)c["client_properties"]?["connection_name"] == clientName);
            return connection?["channels"] == null ? -1 : (long)connection["channels"];
        }

        // Değer art arda üç okumada aynı kalana kadar bekler; son okunan değeri döner.
        // Management istatistikleri 5 sn'de bir güncellenir; okumalar aynı örneğe denk gelmesin diye 6 sn arayla yapılır.
        public static long Stable(Func<long> read, int timeoutMs = 40000)
        {
            long last = long.MinValue;
            int stable = 0;
            T.WaitUntil(() =>
            {
                long now = read();
                stable = now == last ? stable + 1 : 0;
                last = now;
                return stable >= 2;
            }, timeoutMs, 6000);
            return last;
        }

        // Kuyruktaki toplam mesaj (hazır + ack bekleyen); istatistik henüz yoksa -1.
        public static long QueueTotal(string queue)
        {
            string json = Http.GetStringAsync($"/api/queues/{Uri.EscapeDataString(Vhost)}/{Uri.EscapeDataString(queue)}").GetAwaiter().GetResult();
            JObject o = JObject.Parse(json);
            return o["messages"] == null ? -1 : (long)o["messages"];
        }

        // Kuyruğu dinleyen consumer sayısı; istatistik henüz yoksa -1.
        public static long QueueConsumers(string queue)
        {
            string json = Http.GetStringAsync($"/api/queues/{Uri.EscapeDataString(Vhost)}/{Uri.EscapeDataString(queue)}").GetAwaiter().GetResult();
            JObject o = JObject.Parse(json);
            return o["consumers"] == null ? -1 : (long)o["consumers"];
        }

        public static bool QueueEmptyStable(string queue, int timeoutMs)
        {
            // management istatistikleri 5 sn'de bir güncellenir; iki ardışık okumada 0 beklenir
            int zeros = 0;
            return T.WaitUntil(() => { zeros = QueueTotal(queue) == 0 ? zeros + 1 : 0; return zeros >= 2; }, timeoutMs, 3000);
        }

        public static bool CloseConnection(string name)
        {
            var request = new HttpRequestMessage(HttpMethod.Delete, "/api/connections/" + Uri.EscapeDataString(name));
            request.Headers.Add("X-Reason", "integration test");
            return Http.SendAsync(request).GetAwaiter().GetResult().IsSuccessStatusCode;
        }
    }

    public interface ITestConsumer
    {
        string Queue { get; }
        Action<ITestConsumer, Msg, BasicDeliverEventArgs> Handler { get; set; }
        ConcurrentQueue<string> Shutdowns { get; }
        IModel CurrentChannel { get; }
        bool ConsumerListening { get; set; }
        void Ack(BasicDeliverEventArgs e);
        Task StartConsume();
        Task StopConsume();
        void WatchChannel();
    }

    public abstract class TestConsumer : BasicConsumer<Msg>, ITestConsumer
    {
        private IModel _watched;
        public override bool AutoAck => false;
        public string Queue => GetListenQueueName();
        public Action<ITestConsumer, Msg, BasicDeliverEventArgs> Handler { get; set; }
        public ConcurrentQueue<string> Shutdowns { get; } = new ConcurrentQueue<string>();
        public IModel CurrentChannel => GetCurrentConsumer()?.Model;
        public override Action<Msg, BasicDeliverEventArgs> DataReceivedAction => (m, e) => Handler(this, m, e);
        public void Ack(BasicDeliverEventArgs e) => BasicAck(e.DeliveryTag, false);

        // Her yeni kanalın kapanışını kaydeder.
        public void WatchChannel()
        {
            IModel channel = CurrentChannel;
            if (channel == null || ReferenceEquals(channel, _watched))
                return;
            _watched = channel;
            channel.ModelShutdown += (s, a) => Shutdowns.Enqueue($"{a.ReplyCode} {a.ReplyText}");
        }
    }

    public abstract class RawTestConsumer : BasicRawConsumer, ITestConsumer
    {
        private IModel _watched;
        public override bool AutoAck => false;
        public string Queue => GetListenQueueName();
        public Action<ITestConsumer, Msg, BasicDeliverEventArgs> Handler { get; set; }
        public ConcurrentQueue<string> Shutdowns { get; } = new ConcurrentQueue<string>();
        public IModel CurrentChannel => GetCurrentConsumer()?.Model;
        public override Action<object, BasicDeliverEventArgs> DataReceivedAction => (o, e) => Handler(this, JsonConvert.DeserializeObject<Msg>((string)o), e);
        public void Ack(BasicDeliverEventArgs e) => BasicAck(e.DeliveryTag, false);

        public void WatchChannel()
        {
            IModel channel = CurrentChannel;
            if (channel == null || ReferenceEquals(channel, _watched))
                return;
            _watched = channel;
            channel.ModelShutdown += (s, a) => Shutdowns.Enqueue($"{a.ReplyCode} {a.ReplyText}");
        }
    }

    [ListenQueue("it-normal")]
    public class NormalConsumer : TestConsumer { public override ushort PrefectCount { get; set; } = 10; }

    [ListenQueue("it-ack")]
    public class AckConsumer : TestConsumer { public override ushort PrefectCount { get; set; } = 10; }

    [ListenQueue("it-ack-raw")]
    public class RawAckConsumer : RawTestConsumer { public override ushort PrefectCount { get; set; } = 10; }

    [ListenQueue("it-stall")]
    public class StallConsumer : TestConsumer { public override ushort PrefectCount { get; set; } = 1; }

    [ListenQueue("it-pubdrop")]
    public class PubDropConsumer : TestConsumer { public override ushort PrefectCount { get; set; } = 10; }

    [ListenQueue("it-restart")]
    public class RestartConsumer : TestConsumer { public override ushort PrefectCount { get; set; } = 10; }

    [ListenQueue("it-guard-a")]
    public class GuardConsumerA : TestConsumer { public override ushort PrefectCount { get; set; } = 1; }

    [ListenQueue("it-guard-b")]
    public class GuardConsumerB : TestConsumer { public override ushort PrefectCount { get; set; } = 1; }

    [ListenQueue("it-guard-c")]
    public class GuardConsumerC : TestConsumer { public override ushort PrefectCount { get; set; } = 1; }

    [ListenQueue("it-ack-then-throw")]
    public class AckThenThrowConsumer : TestConsumer { public override ushort PrefectCount { get; set; } = 1; }

    [ListenQueue("it-autoack-throw")]
    public class AutoAckThrowConsumer : TestConsumer
    {
        public override bool AutoAck => true;
        public override ushort PrefectCount { get; set; } = 1;
    }

    [ListenQueue("it-stop")]
    public class StopConsumer : TestConsumer { public override ushort PrefectCount { get; set; } = 10; }

    [ListenQueue("it-stop-raw")]
    public class RawStopConsumer : RawTestConsumer { public override ushort PrefectCount { get; set; } = 10; }

    [ListenQueue("it-prefetch")]
    public class PrefetchConsumer : TestConsumer { public override ushort PrefectCount { get; set; } = 5; }

    [ListenQueue("it-exchange-bad")]
    public class BadExchangeConsumer : TestConsumer
    {
        // Header değeri AMQP tablosuna yazılamayan bir tiptedir: QueueBind istemci tarafında hata verir, kanal broker'da açık kalır.
        public override ExchangeContent ExchangeContent { get; set; } = new ExchangeContent
        {
            ExchangeName = "it-exchange-bad-ex",
            ExchangeType = "headers",
            RoutingKey = string.Empty,
            Headers = new Dictionary<string, object> { { "bad", Guid.NewGuid() } }
        };
    }

    [ListenQueue("it-idle")]
    public class IdleConsumer : TestConsumer { public override ushort PrefectCount { get; set; } = 10; }

    [ListenQueue("it-close")]
    public class CloseConsumer : TestConsumer { public override ushort PrefectCount { get; set; } = 10; }

    public static class Program
    {
        private static readonly List<ITestConsumer> Consumers = new List<ITestConsumer>();
        private static RabbitMqPublisher<Msg> Publisher => RabbitMqPublisher<Msg>.Instance;
        private static string Host => Environment.GetEnvironmentVariable("HOSTNAME");

        private static T1 Start<T1>(T1 consumer) where T1 : ITestConsumer
        {
            lock (Consumers)
                Consumers.Add(consumer);
            consumer.StartConsume().Wait();
            T.WaitUntil(() => consumer.CurrentChannel != null && consumer.CurrentChannel.IsOpen, 20000, 50);
            consumer.WatchChannel();
            return consumer;
        }

        public static int Main()
        {
            // Senaryolar kanal ve bağlantı kapatır, broker'ın durdurulmasını bekler; yalnızca geçici test broker'ına karşı çalıştırılır.
            if (Environment.GetEnvironmentVariable("RABBITMQ_TEST_ENABLE") != "1")
                throw new InvalidOperationException("Explicit RABBITMQ_TEST_ENABLE=1 is required.");
            foreach (string key in new[] { "ELASTIC_URI", "ELASTIC_USERNAME", "ELASTIC_PASSWORD", "ELASTIC_URI_SSL" })
                Environment.SetEnvironmentVariable(key, null);

            var lib = typeof(BasicRawConsumer).Assembly.GetName();
            string vhost = Uri.UnescapeDataString(new Uri(Environment.GetEnvironmentVariable("RABBITMQ_URI")).AbsolutePath.TrimStart('/'));
            Mgmt.Vhost = vhost.Length == 0 ? "/" : vhost;
            T.Log($"IT basliyor | {lib.Name} {lib.Version} | RabbitMQ.Client {typeof(IModel).Assembly.GetName().Version} | {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription} | host={Host} vhost={Mgmt.Vhost}");

            // Kanal kapanışlarını izleyen arka plan döngüsü
            new Thread(() =>
            {
                while (true)
                {
                    lock (Consumers)
                        foreach (ITestConsumer consumer in Consumers)
                            try { consumer.WatchChannel(); } catch { }
                    Thread.Sleep(20);
                }
            }) { IsBackground = true }.Start();

            Run("S1", Scenario1Normal);
            Run("S2", () => Scenario2OldAcks("S2", new AckConsumer(), "BasicConsumer<T>"));
            Run("S2R", () => Scenario2OldAcks("S2R", new RawAckConsumer(), "BasicRawConsumer"));
            Run("S3", Scenario3PublishWhileConsumerConnectionBlocked);
            Run("S4", Scenario4PublishConnectionClosedByBroker);
            Run("S5", Scenario5BrokerRestart);
            Run("S6", () =>
            {
                Scenario6ChannelClosedWhileCallbackRuns("S6a", new GuardConsumerA());
                Scenario6ChannelClosedWhileCallbackRuns("S6b", new GuardConsumerB());
                Scenario6ChannelClosedWhileCallbackRuns("S6c", new GuardConsumerC());
            });
            Run("S7", () =>
            {
                Scenario7ExceptionAfterAck("S7a", new AckThenThrowConsumer(), "handler ack'ten sonra exception firlatiyor");
                Scenario7ExceptionAfterAck("S7b", new AutoAckThrowConsumer(), "otomatik ack'li consumer'da handler exception firlatiyor");
            });
            Run("S8", () => Scenario8StopThenStart("S8", new StopConsumer(), "BasicConsumer<T>"));
            Run("S8R", () => Scenario8StopThenStart("S8R", new RawStopConsumer(), "BasicRawConsumer"));
            Run("S9", Scenario9ChangePrefetchCount);
            Run("S10", Scenario10ExchangeChannelNotLeaked);
            Run("S11", Scenario11CloseConnections);

            int failed = T.Results.Count(r => !r.pass);
            T.Log($"RESULT summary {T.Results.Count - failed}/{T.Results.Count} gecti");
            Environment.Exit(failed);
            return failed;
        }

        // SCENARIOS ortam değişkeni verilirse yalnızca oradaki senaryolar koşar (ör. "S1,S2,S3,S4"). S5 betiğin broker'ı durdurmasını bekler.
        private static void Run(string name, Action scenario)
        {
            string only = Environment.GetEnvironmentVariable("SCENARIOS");
            if (!string.IsNullOrWhiteSpace(only) && !only.Split(',').Select(s => s.Trim()).Contains(name))
                return;

            T.Log($"===== {name} basliyor =====");
            try { scenario(); }
            catch (Exception ex) { T.Check($"{name} senaryo exception'siz tamamlandi", false, ex.ToString()); }
            T.Log($"===== {name} bitti | threadpool thread={ThreadPool.ThreadCount} bekleyen is={ThreadPool.PendingWorkItemCount} surec thread={Process.GetCurrentProcess().Threads.Count} =====");
        }

        // S1: 20 mesaj publish edilir, hepsi bir kez işlenir; consumer ve publish için ayrı bağlantı vardır.
        private static void Scenario1Normal()
        {
            var got = new ConcurrentDictionary<int, int>();
            var consumer = Start(new NormalConsumer());
            consumer.Handler = (self, m, e) => { got.AddOrUpdate(m.Id, 1, (k, v) => v + 1); self.Ack(e); };

            int published = 0;
            for (int i = 1; i <= 20; i++)
                if (Publisher.PublishWithStatus(consumer.Queue, new Msg { Id = i, Kind = "work" }))
                    published++;

            bool allConsumed = T.WaitUntil(() => got.Count == 20, 20000);
            bool empty = Mgmt.QueueEmptyStable(consumer.Queue, 30000);
            T.Check("S1 normal akis: 20 publish, 20 mesaj birer kez islendi, kuyruk bos",
                published == 20 && allConsumed && got.Values.All(v => v == 1) && empty,
                $"publish={published}/20 islenen={got.Count} birden fazla islenen={got.Values.Count(v => v > 1)} kuyruk bos={empty}");

            int consumerConnections = 0, publishConnections = 0;
            T.WaitUntil(() =>
            {
                consumerConnections = Mgmt.CountByClientName(Host);
                publishConnections = Mgmt.CountByClientName(Host + "-publish");
                return consumerConnections == 1 && publishConnections == 1;
            }, 20000, 1000);
            T.Check("S1 baglantilar: consumer ve publish ayri baglanti kullaniyor",
                consumerConnections == 1 && publishConnections == 1,
                $"'{Host}' adli baglanti={consumerConnections}, '{Host}-publish' adli baglanti={publishConnections}; tum adlar: {string.Join(", ", Mgmt.Connections().Select(c => c.clientName))}");
        }

        // S2: ilk kanal, callback'i çalışırken ve prefetch ile alınmış 9 mesaj istemcide sıradayken yapay bir 406 ile kapatılır.
        // Callback dönene kadar consumer yeniden başlamaz; sıradaki mesajlar handler'a verilmez; hepsi yeni kanalda bir kez işlenir.
        // Eski kod: consumer 10 sn sonra yeniden başlar, eski kanalın ack'leri yeni kanala gider, broker yeni kanalı "unknown delivery tag" ile kapatır.
        private static void Scenario2OldAcks(string id, ITestConsumer consumer, string baseClass)
        {
            object sync = new object();
            string firstConsumerTag = null;
            var firstStarted = new ManualResetEventSlim(false);
            var secondStarted = new ManualResetEventSlim(false);
            var gate = new ManualResetEventSlim(false);
            var probeGot = new ManualResetEventSlim(false);
            int oldCallbacks = 0, oldAckThrows = 0, newCallbacks = 0, newAckThrows = 0;
            var newAcked = new ConcurrentDictionary<int, int>();

            consumer.Handler = (self, m, e) =>
            {
                if (m.Kind == "probe")
                {
                    try { self.Ack(e); } catch { }
                    probeGot.Set();
                    return;
                }

                bool fromFirstChannel;
                lock (sync)
                {
                    firstConsumerTag ??= e.ConsumerTag;
                    fromFirstChannel = e.ConsumerTag == firstConsumerTag;
                }

                if (fromFirstChannel)
                {
                    Interlocked.Increment(ref oldCallbacks);
                    firstStarted.Set();
                    gate.Wait();
                    try { self.Ack(e); }
                    catch (Exception ex) { Interlocked.Increment(ref oldAckThrows); T.Log($"{id} eski kanal ack exception id={m.Id} tag={e.DeliveryTag}: {ex.GetType().Name}"); }
                }
                else
                {
                    Interlocked.Increment(ref newCallbacks);
                    secondStarted.Set();
                    Thread.Sleep(400); // yeni kanalda tag'ler bir süre açık kalsın
                    try { self.Ack(e); newAcked.AddOrUpdate(m.Id, 1, (k, v) => v + 1); }
                    catch (Exception ex) { Interlocked.Increment(ref newAckThrows); T.Log($"{id} yeni kanal ack exception id={m.Id} tag={e.DeliveryTag}: {ex.GetType().Name}"); }
                }
            };
            Start(consumer);

            for (int i = 1; i <= 10; i++)
                Publisher.PublishWithStatus(consumer.Queue, new Msg { Id = i, Kind = "work" });
            firstStarted.Wait(TimeSpan.FromSeconds(20));
            Thread.Sleep(1500); // prefetch penceresi dolsun

            IModel original = consumer.CurrentChannel;
            // Kütüphanenin ModelShutdown işleyicisi önce çalışır; ana okuma döngüsü 1,5 sn oyalanınca kütüphanenin kendi
            // kapatması yarışı kazanır ve okuma döngüsü eski callback'leri beklemez (eski ack'lerin yeni kanala ulaştığı dal).
            original.ModelShutdown += (s, a) => { T.Log($"{id} HOOK ana okuma dongusu 1500 ms oyalaniyor"); Thread.Sleep(1500); };
            T.Log($"{id} TRIGGER ilk kanal kapanisi (yapay): bilinmeyen tag 999999 ack'leniyor");
            try { original.BasicAck(999999, false); } catch (Exception ex) { T.Log($"{id} trigger exception {ex.GetType().Name}"); }

            // Kütüphane yeniden başlatmayı 10 sn (raw: 3 sn) sonra dener; eski kanalın callback'i sürdüğü için başlamamalı.
            bool restartedWhileOldRunning = secondStarted.Wait(TimeSpan.FromSeconds(25));
            T.Log($"{id} eski callback surerken yeni kanal callback'i goruldu={restartedWhileOldRunning}; eski kanalin callback'i serbest birakiliyor");
            gate.Set();

            // Yeni kanal 10 mesajı ack'lesin ya da sonradan bir 406 görülsün; ardından geç gelecek 406'lar için bekle.
            Func<List<string>> later406 = () => consumer.Shutdowns.Where(x => x.Contains("unknown delivery tag") && !x.Contains("999999")).ToList();
            T.WaitUntil(() => newAcked.Count >= 10 || later406().Count > 0, 60000);
            Thread.Sleep(15000);

            T.Check($"{id} [{baseClass}] eski kanalin callback'i surerken consumer yeniden baslamadi (iki mesaj ayni anda islenmedi)", !restartedWhileOldRunning,
                $"eski callback surerken yeni kanal callback'i goruldu={restartedWhileOldRunning}");
            List<string> later = later406();
            T.Check($"{id} [{baseClass}] eski kanalin ack'leri yeni kanala gitmedi: sonradan 406 yok", later.Count == 0,
                $"sonradan 'unknown delivery tag' kapanisi={later.Count} [{string.Join(" | ", later)}]; tum kanal kapanislari: [{string.Join(" | ", consumer.Shutdowns)}]");
            T.Check($"{id} [{baseClass}] kapanan kanalin siradaki mesajlari handler'a verilmedi; calisan callback'in ack'i exception firlatmadan atlandi", oldCallbacks == 1 && oldAckThrows == 0,
                $"eski kanal callback'i={oldCallbacks} (prefetch 10), ack exception={oldAckThrows}");
            bool empty = Mgmt.QueueEmptyStable(consumer.Queue, 30000);
            T.Check($"{id} [{baseClass}] yeniden teslim edilen 10 mesaj yeni kanalda islenip ack'lendi, kuyruk bos",
                newAcked.Count == 10 && newAckThrows == 0 && empty,
                $"yeni kanal callback'i={newCallbacks}, ack'lenen farkli mesaj={newAcked.Count}/10, ack exception={newAckThrows}, kuyruk bos={empty}");

            Publisher.PublishWithStatus(consumer.Queue, new Msg { Id = 9000, Kind = "probe" });
            bool alive = probeGot.Wait(TimeSpan.FromSeconds(60));
            T.Check($"{id} [{baseClass}] consumer dinlemeye devam ediyor", alive, $"sonradan gonderilen mesaj islendi={alive}");
        }

        // S3: consumer bağlantısının okuma döngüsü bloke edilir (canlıdaki takılmanın karşılığı); o sırada publish yapılır.
        // Eski kod: publish aynı bağlantıdan kanal açmaya çalıştığı için bloke bitene kadar bekler.
        private static void Scenario3PublishWhileConsumerConnectionBlocked()
        {
            const int blockMs = 12000;
            var got = new ConcurrentDictionary<int, int>();
            var consumer = Start(new StallConsumer());
            consumer.Handler = (self, m, e) => { got[m.Id] = 1; try { self.Ack(e); } catch { } };

            Publisher.PublishWithStatus(consumer.Queue, new Msg { Id = 1, Kind = "work" });
            T.WaitUntil(() => got.ContainsKey(1), 20000);

            var blockStarted = new ManualResetEventSlim(false);
            IModel channel = consumer.CurrentChannel;
            channel.ModelShutdown += (s, a) =>
            {
                T.Log($"S3 HOOK consumer baglantisinin okuma dongusu {blockMs} ms bloke ediliyor");
                blockStarted.Set();
                Thread.Sleep(blockMs);
                T.Log("S3 HOOK bloke bitti");
            };
            try { channel.BasicAck(999999, false); } catch { }
            blockStarted.Wait(TimeSpan.FromSeconds(20));

            // Koşul doğrulaması: consumer bağlantısında kanal açmak bloke bitene kadar bekliyor mu
            var probeWatch = Stopwatch.StartNew();
            long consumerConnectionOpenMs = -1;
            Task probe = Task.Run(() =>
            {
                try { using (RabbitMqConnection.Instance.GetConnection().CreateModel()) { } }
                catch (Exception ex) { T.Log($"S3 consumer baglantisi kanal denemesi: {ex.GetType().Name}"); }
                consumerConnectionOpenMs = probeWatch.ElapsedMilliseconds;
            });
            Thread.Sleep(500);

            var times = new List<long>();
            int ok = 0;
            for (int i = 1; i <= 5; i++)
            {
                var watch = Stopwatch.StartNew();
                bool result = Publisher.PublishWithStatus("it-stall-out", new Msg { Id = i, Kind = "work" });
                watch.Stop();
                times.Add(watch.ElapsedMilliseconds);
                if (result) ok++;
            }
            bool stillBlocked = !probe.IsCompleted;
            probe.Wait(TimeSpan.FromSeconds(60));

            T.Check("S3 kosul: consumer baglantisi gercekten bloke (o baglantida kanal acmak bekliyor)", consumerConnectionOpenMs >= 5000,
                $"consumer baglantisinda kanal acma suresi={consumerConnectionOpenMs} ms");
            T.Check("S3 consumer baglantisi blokeyken publish etkilenmedi", ok == 5 && times.Max() < 2000 && stillBlocked,
                $"basarili publish={ok}/5, sureler(ms)=[{string.Join(",", times)}], publish'ler bittiginde consumer baglantisi hala bloke={stillBlocked}");

            Publisher.PublishWithStatus(consumer.Queue, new Msg { Id = 1000, Kind = "work" });
            bool alive = T.WaitUntil(() => got.ContainsKey(1000), 90000);
            T.Check("S3 bloke bitince consumer yeniden dinliyor", alive, $"sonradan gonderilen mesaj islendi={alive}");

            // İstemcinin consumer'a bildirimi bloke bitince (ilk kapatmadan 12 sn sonra) gelir; ikinci bir kapatma başlamamalı.
            Thread.Sleep(15000);
            long consumers = -1;
            int stable = 0;
            T.WaitUntil(() =>
            {
                long now = Mgmt.QueueConsumers(consumer.Queue);
                stable = now == consumers ? stable + 1 : 0;
                consumers = now;
                return stable >= 2;
            }, 25000, 4000);
            T.Check("S3 gec gelen kapanis sinyali ikinci kapatma baslatmadi: kuyrukta tek consumer", consumers == 1 && consumer.Shutdowns.Count == 1,
                $"kuyruktaki consumer sayisi={consumers}, kanal kapanislari=[{string.Join(" | ", consumer.Shutdowns)}]");
        }

        // S4: publish bağlantısı broker tarafından kapatılır; hemen ardından publish yapılır.
        private static void Scenario4PublishConnectionClosedByBroker()
        {
            var got = new ConcurrentDictionary<int, int>();
            var consumer = Start(new PubDropConsumer());
            consumer.Handler = (self, m, e) => { got[m.Id] = 1; try { self.Ack(e); } catch { } };

            Publisher.PublishWithStatus(consumer.Queue, new Msg { Id = 0, Kind = "work" });
            T.WaitUntil(() => got.ContainsKey(0), 20000);

            string publishName = Host + "-publish";
            List<(string name, string clientName)> publishConnections = null;
            T.WaitUntil(() => { publishConnections = Mgmt.Connections().Where(c => c.clientName == publishName).ToList(); return publishConnections.Count == 1; }, 20000, 1000);
            if (publishConnections == null || publishConnections.Count != 1)
            {
                T.Check("S4 publish baglantisi broker'dan kapatildi: 20 publish'in hepsi basarili ve tuketildi", false, $"'{publishName}' adli baglanti sayisi={publishConnections?.Count ?? 0} (ayri publish baglantisi yok)");
                T.Check("S4 yeniden baglaninca tek publish baglantisi var (baglanti birikmiyor)", false, "ayri publish baglantisi yok");
                return;
            }

            bool closed = Mgmt.CloseConnection(publishConnections[0].name);
            T.Log($"S4 publish baglantisi management API ile kapatildi={closed}");

            var times = new List<long>();
            int ok = 0;
            for (int i = 1; i <= 20; i++)
            {
                var watch = Stopwatch.StartNew();
                bool result = Publisher.PublishWithStatus(consumer.Queue, new Msg { Id = i, Kind = "work" });
                watch.Stop();
                times.Add(watch.ElapsedMilliseconds);
                if (result) ok++;
            }
            bool allConsumed = T.WaitUntil(() => Enumerable.Range(1, 20).All(got.ContainsKey), 30000);
            T.Check("S4 publish baglantisi broker'dan kapatildi: 20 publish'in hepsi basarili ve tuketildi", closed && ok == 20 && allConsumed,
                $"basarili publish={ok}/20, tuketilen={Enumerable.Range(1, 20).Count(got.ContainsKey)}/20, tekrar deneme gorulen publish (>=900 ms)={times.Count(t => t >= 900)}, en uzun={times.Max()} ms");

            int count = -1, stable = 0;
            T.WaitUntil(() => { count = Mgmt.CountByClientName(publishName); stable = count == 1 ? stable + 1 : 0; return stable >= 3; }, 30000, 2000);
            T.Check("S4 yeniden baglaninca tek publish baglantisi var (baglanti birikmiyor)", count == 1, $"'{publishName}' adli baglanti sayisi={count}");
        }

        // S6: kanal, callback'i çalışırken kapanır ve callback kütüphanenin 10 sn'lik yeniden başlatma beklemesinden uzun sürer (16 sn).
        // Oyalama (hook) yoktur; canlıdaki durumun karşılığıdır. Sonunda kuyrukta tek consumer kalmış olmalı.
        private static void Scenario6ChannelClosedWhileCallbackRuns(string id, TestConsumer consumer)
        {
            const int workMs = 16000;
            var slowStarted = new ManualResetEventSlim(false);
            var slowDone = new ManualResetEventSlim(false);
            var probes = new ConcurrentDictionary<int, int>();
            int slowCallbacks = 0, overlapped = 0;
            consumer.Handler = (self, m, e) =>
            {
                if (m.Kind == "probe")
                {
                    probes.AddOrUpdate(m.Id, 1, (k, v) => v + 1);
                    try { self.Ack(e); } catch { }
                    return;
                }
                bool first = Interlocked.Increment(ref slowCallbacks) == 1;
                // Yeniden teslim, ilk callback bitmeden işlenmeye başlarsa iki mesaj aynı consumer nesnesinde üst üste binmiştir.
                if (!first && !slowDone.IsSet)
                    Interlocked.Increment(ref overlapped);
                slowStarted.Set();
                if (first)
                    Thread.Sleep(workMs);
                try { self.Ack(e); } catch { }
                if (first)
                    slowDone.Set();
            };
            Start(consumer);

            Publisher.PublishWithStatus(consumer.Queue, new Msg { Id = 1, Kind = "slow" });
            slowStarted.Wait(TimeSpan.FromSeconds(20));
            Thread.Sleep(500);

            T.Log($"{id} TRIGGER kanal callback calisirken kapatiliyor (bilinmeyen tag 999999)");
            try { consumer.CurrentChannel.BasicAck(999999, false); } catch { }

            // Consumer bağlantısının okuma döngüsü callback'i bekliyor mu (takılan dal)?
            Thread.Sleep(300);
            var probeWatch = Stopwatch.StartNew();
            long openMs = -1;
            Task probe = Task.Run(() =>
            {
                try { using (RabbitMqConnection.Instance.GetConnection().CreateModel()) { } } catch { }
                openMs = probeWatch.ElapsedMilliseconds;
            });

            slowDone.Wait(TimeSpan.FromSeconds(40));
            probe.Wait(TimeSpan.FromSeconds(40));
            T.Log($"{id} callback bitti; consumer baglantisinda kanal acma suresi={openMs} ms ({(openMs >= 5000 ? "okuma dongusu callback'i bekledi" : "beklemedi")})");
            Thread.Sleep(30000); // olası ikinci kapatma (10 sn) ve yeniden başlatma otursun

            long consumers = -1;
            int stable = 0;
            T.WaitUntil(() =>
            {
                long now = Mgmt.QueueConsumers(consumer.Queue);
                stable = now == consumers ? stable + 1 : 0;
                consumers = now;
                return stable >= 2;
            }, 25000, 4000);

            for (int i = 100; i < 103; i++)
                Publisher.PublishWithStatus(consumer.Queue, new Msg { Id = i, Kind = "probe" });
            bool alive = T.WaitUntil(() => probes.Count == 3, 30000);

            T.Check($"{id} [BasicConsumer<T>] kanal callback calisirken kapandi: kuyrukta tek consumer kaldi, yeniden teslim eski callback bitmeden islenmedi", consumers == 1 && alive && overlapped == 0,
                $"kuyruktaki consumer sayisi={consumers}, ust uste binen callback={overlapped}, okuma dongusu callback'i bekledi={(openMs >= 5000)} ({openMs} ms), kanal kapanislari=[{string.Join(" | ", consumer.Shutdowns)}], sonradan gonderilen 3 mesaj islendi={alive}, yavas callback sayisi={slowCallbacks}");
        }

        // S7: handler mesajı ack'ledikten sonra exception fırlatır (finally içinde önce ack, sonra korumasız kod kalıbı);
        // ikinci durumda otomatik ack'li consumer'ın handler'ı exception fırlatır. Kütüphane ack'lenmiş mesaja nack atarsa
        // broker kanalı "406 unknown delivery tag" ile kapatır. İki durumda da kanal kapanmamalı.
        private static void Scenario7ExceptionAfterAck(string id, TestConsumer consumer, string title)
        {
            var handled = new ConcurrentDictionary<int, int>();
            consumer.Handler = (self, m, e) =>
            {
                handled.AddOrUpdate(m.Id, 1, (k, v) => v + 1);
                self.Ack(e);
                if (m.Kind != "probe")
                    throw new InvalidOperationException("ack'ten sonra hata");
            };
            Start(consumer);

            for (int i = 1; i <= 3; i++)
                Publisher.PublishWithStatus(consumer.Queue, new Msg { Id = i, Kind = "work" });
            T.WaitUntil(() => handled.Count == 3, 30000);
            Thread.Sleep(3000); // broker'ın olası kanal kapatması ulaşsın

            Publisher.PublishWithStatus(consumer.Queue, new Msg { Id = 100, Kind = "probe" });
            bool alive = T.WaitUntil(() => handled.ContainsKey(100), 40000);
            bool empty = Mgmt.QueueEmptyStable(consumer.Queue, 30000);

            T.Check($"{id} {title}: kanal kapanmadi",
                consumer.Shutdowns.IsEmpty && handled.Count == 4 && handled.Values.All(v => v == 1) && alive && empty,
                $"kanal kapanislari=[{string.Join(" | ", consumer.Shutdowns)}], islenen mesaj={handled.Count}/4, birden fazla islenen={handled.Values.Count(v => v > 1)}, sonradan gonderilen mesaj islendi={alive}, kuyruk bos={empty}");
        }

        // S8: consumer StopConsume ile durdurulur, durdurma beklerken kuyruğa mesaj yazılır, sonra StartConsume ile yeniden başlatılır.
        // Eski kod: tüketim broker'da iptal edilmediği için bekleme sırasında yazılan mesajlar durdurulan consumer'a teslim edilip düşer
        // (yeniden başlatınca redelivered gelir); durdurulup başlatılan consumer kanalı kapanınca bir daha bağlanmaz.
        private static void Scenario8StopThenStart(string id, ITestConsumer consumer, string baseClass)
        {
            var handled = new ConcurrentDictionary<int, int>();
            var redelivered = new ConcurrentDictionary<int, bool>();
            consumer.Handler = (self, m, e) =>
            {
                handled.AddOrUpdate(m.Id, 1, (k, v) => v + 1);
                redelivered[m.Id] = e.Redelivered;
                try { self.Ack(e); } catch { }
            };
            Start(consumer);

            Publisher.PublishWithStatus(consumer.Queue, new Msg { Id = 1, Kind = "work" });
            T.WaitUntil(() => handled.ContainsKey(1), 20000);

            int[] duringStop = Enumerable.Range(10, 5).ToArray();
            var stopWatch = Stopwatch.StartNew();
            Task stop = consumer.StopConsume();
            Thread.Sleep(3000);
            foreach (int i in duringStop)
                Publisher.PublishWithStatus(consumer.Queue, new Msg { Id = i, Kind = "work" });
            stop.Wait();
            stopWatch.Stop();
            T.Log($"{id} StopConsume {stopWatch.ElapsedMilliseconds} ms surdu");

            // Durdurmanın sinyalleri bir kapatma / yeniden başlatma başlattıysa otursun (BasicConsumer<T> 10 sn, BasicRawConsumer 3 sn).
            Thread.Sleep(20000);
            long consumers = Mgmt.Stable(() => Mgmt.QueueConsumers(consumer.Queue));
            long waiting = Mgmt.Stable(() => Mgmt.QueueTotal(consumer.Queue));
            int handledWhileStopped = duringStop.Count(handled.ContainsKey);
            T.Check($"{id} [{baseClass}] StopConsume: consumer durdu ve kendiliginden yeniden baslamadi; bekleme sirasinda yazilan mesajlar kuyrukta",
                consumers == 0 && waiting == duringStop.Length && handledWhileStopped == 0 && !consumer.ConsumerListening,
                $"kuyruktaki consumer sayisi={consumers}, kuyruktaki mesaj={waiting}/{duringStop.Length}, durdurma sirasinda islenen={handledWhileStopped}, ConsumerListening={consumer.ConsumerListening}, StopConsume suresi={stopWatch.ElapsedMilliseconds} ms, kanal kapanislari=[{string.Join(" | ", consumer.Shutdowns)}]");

            consumer.StartConsume().Wait();
            bool consumed = T.WaitUntil(() => duringStop.All(handled.ContainsKey), 30000);
            int redeliveredCount = duringStop.Count(i => redelivered.TryGetValue(i, out bool r) && r);
            T.Check($"{id} [{baseClass}] tuketim broker'da iptal edildi: bekleme sirasinda yazilan mesajlar durdurulan consumer'a teslim edilmedi",
                consumed && redeliveredCount == 0,
                $"yeniden baslatinca islenen={duringStop.Count(handled.ContainsKey)}/{duringStop.Length}, bunlardan yeniden teslim (redelivered) gelen={redeliveredCount}");

            T.WaitUntil(() => consumer.CurrentChannel != null && consumer.CurrentChannel.IsOpen, 20000, 50);
            consumer.WatchChannel();
            T.Log($"{id} TRIGGER yeniden baslatilan consumer'in kanali kapatiliyor (bilinmeyen tag 999999)");
            try { consumer.CurrentChannel.BasicAck(999999, false); } catch (Exception ex) { T.Log($"{id} trigger exception {ex.GetType().Name}"); }
            Thread.Sleep(2000);
            Publisher.PublishWithStatus(consumer.Queue, new Msg { Id = 100, Kind = "probe" });
            bool back = T.WaitUntil(() => handled.ContainsKey(100), 60000);
            long consumersAfter = Mgmt.Stable(() => Mgmt.QueueConsumers(consumer.Queue));
            T.Check($"{id} [{baseClass}] durdurulup baslatilan consumer, kanali kapaninca yeniden baglandi",
                back && consumersAfter == 1,
                $"kanal kapandiktan sonra gonderilen mesaj islendi={back}, kuyruktaki consumer sayisi={consumersAfter}, kanal kapanislari=[{string.Join(" | ", consumer.Shutdowns)}]");
        }

        // S9: ChangePrefetchCount consumer'ı durdurup yeni prefetch ile yeniden başlatır.
        // Eski kod: durdurmanın kendi sinyali bir kapatma başlatır ve consumer "dinlemiyor" durumuna düşer; sonraki çağrı açık kanalın
        // üstüne ikinci bir kanal açar (kuyrukta iki consumer), kanal kapanınca consumer bir daha bağlanmaz.
        private static void Scenario9ChangePrefetchCount()
        {
            var handled = new ConcurrentDictionary<int, int>();
            var consumer = new PrefetchConsumer();
            consumer.Handler = (self, m, e) => { handled.AddOrUpdate(m.Id, 1, (k, v) => v + 1); try { self.Ack(e); } catch { } };
            Start(consumer);

            Publisher.PublishWithStatus(consumer.Queue, new Msg { Id = 1, Kind = "work" });
            T.WaitUntil(() => handled.ContainsKey(1), 20000);

            for (ushort prefetch = 2; prefetch <= 3; prefetch++)
            {
                var watch = Stopwatch.StartNew();
                consumer.ChangePrefetchCount(prefetch);
                T.Log($"S9 ChangePrefetchCount({prefetch}) {watch.ElapsedMilliseconds} ms surdu");
                // Durdurmanın sinyalleri bir kapatma başlattıysa (10 sn) otursun.
                Thread.Sleep(13000);
            }

            long consumers = Mgmt.Stable(() => Mgmt.QueueConsumers(consumer.Queue));
            Publisher.PublishWithStatus(consumer.Queue, new Msg { Id = 50, Kind = "work" });
            bool alive = T.WaitUntil(() => handled.ContainsKey(50), 30000);
            T.Check("S9 [BasicConsumer<T>] iki ChangePrefetchCount cagrisindan sonra kuyrukta tek consumer var ve mesaj isleniyor",
                consumers == 1 && alive && consumer.ConsumerListening,
                $"kuyruktaki consumer sayisi={consumers}, sonradan gonderilen mesaj islendi={alive}, ConsumerListening={consumer.ConsumerListening}, kanal kapanislari=[{string.Join(" | ", consumer.Shutdowns)}]");

            T.Log("S9 TRIGGER kanal kapatiliyor (bilinmeyen tag 999999)");
            try { consumer.CurrentChannel.BasicAck(999999, false); } catch (Exception ex) { T.Log($"S9 trigger exception {ex.GetType().Name}"); }
            Thread.Sleep(2000);
            Publisher.PublishWithStatus(consumer.Queue, new Msg { Id = 100, Kind = "probe" });
            bool back = T.WaitUntil(() => handled.ContainsKey(100), 60000);
            long consumersAfter = Mgmt.Stable(() => Mgmt.QueueConsumers(consumer.Queue));
            T.Check("S9 [BasicConsumer<T>] ChangePrefetchCount sonrasi kanal kapaninca consumer yeniden baglandi",
                back && consumersAfter == 1 && consumer.ConsumerListening,
                $"kanal kapandiktan sonra gonderilen mesaj islendi={back}, kuyruktaki consumer sayisi={consumersAfter}, ConsumerListening={consumer.ConsumerListening}, kanal kapanislari=[{string.Join(" | ", consumer.Shutdowns)}]");
        }

        // S10: exchange consumer'ının bağlaması (QueueBind) istemci tarafında hata verir; consumer 10 sn'de bir yeniden dener.
        // Eski kod: her denemede açılan kanal kapatılmaz, consumer bağlantısındaki kanal sayısı deneme başına bir artar;
        // dinlemeyen consumer'da StopConsume hiçbir şey yapmaz, hata nedeni kalkınca consumer kendiliğinden başlar.
        private static void Scenario10ExchangeChannelNotLeaked()
        {
            // Consumer bağlantısı açık ve kanal sayısı sabit olsun diye sağlıklı bir consumer dinlemededir.
            var idle = new IdleConsumer();
            idle.Handler = (self, m, e) => { try { self.Ack(e); } catch { } };
            Start(idle);
            Thread.Sleep(12000); // yeni kanal management istatistiğine yansısın
            long before = Mgmt.Stable(() => Mgmt.ChannelsByClientName(Host));

            var consumer = new BadExchangeConsumer();
            consumer.Handler = (self, m, e) => { try { self.Ack(e); } catch { } };
            string directError = null;
            try { RabbitMqConnection.Instance.GetExchangeChannel(consumer.ExchangeContent, consumer.Queue, true).Dispose(); }
            catch (Exception ex) { directError = ex.GetType().Name; }

            consumer.StartConsume().Wait();
            // Yaklaşık 5 deneme: ilk başlatma ve 10 sn arayla yeniden denemeler.
            Thread.Sleep(45000);
            bool listening = consumer.ConsumerListening;
            var stopWatch = Stopwatch.StartNew();
            consumer.StopConsume().Wait();
            stopWatch.Stop();
            Thread.Sleep(12000); // süren deneme bitsin, kanal sayısı istatistiğe yansısın
            long after = Mgmt.Stable(() => Mgmt.ChannelsByClientName(Host));

            T.Check("S10 kosul: exchange baglamasi istemci tarafinda hata veriyor (kanal broker'da acik kalir), consumer dinlemeye gecemiyor",
                directError == "WireFormattingException" && !listening,
                $"GetExchangeChannel hatasi={directError ?? "yok"}, ConsumerListening={listening}");
            T.Check("S10 exchange baglamasi hata verdiginde acilan kanal kapatildi: consumer baglantisinda kanal birikmedi",
                before >= 1 && after == before,
                $"consumer baglantisindaki kanal sayisi: once={before}, 1 dogrudan cagri ve yaklasik 5 denemeden sonra={after}");

            // Consumer yeniden deneme döngüsündeyken (dinlemiyorken) durduruldu. Hata nedeni kaldırılır: döngü sürüyor olsaydı sıradaki deneme başarılı olurdu.
            consumer.ExchangeContent.Headers = new Dictionary<string, object> { { "ok", "1" } };
            Thread.Sleep(25000);
            long consumers = Mgmt.Stable(() => Mgmt.QueueConsumers(consumer.Queue));
            T.Check("S10 yeniden deneme dongusundeyken durdurulan consumer, hata nedeni kalkinca kendiliginden baslamadi",
                stopWatch.ElapsedMilliseconds < 5000 && consumers == 0 && !consumer.ConsumerListening,
                $"StopConsume suresi={stopWatch.ElapsedMilliseconds} ms (dinlemeyen consumer'da hemen doner), kuyruktaki consumer sayisi={consumers}, ConsumerListening={consumer.ConsumerListening}");
        }

        // S11: consumer'lar durdurulduktan sonra CloseConnections çağrılır; consumer ve publish bağlantıları kapanır ve geri gelmez.
        // Sonradan yapılan publish yeni bağlantı açar.
        private static void Scenario11CloseConnections()
        {
            var handled = new ConcurrentDictionary<int, int>();
            var consumer = new CloseConsumer();
            consumer.Handler = (self, m, e) => { handled[m.Id] = 1; try { self.Ack(e); } catch { } };
            Start(consumer);
            Publisher.PublishWithStatus(consumer.Queue, new Msg { Id = 1, Kind = "work" });
            T.WaitUntil(() => handled.ContainsKey(1), 20000);

            string publishName = Host + "-publish";
            int consumerBefore = -1, publishBefore = -1;
            T.WaitUntil(() =>
            {
                consumerBefore = Mgmt.CountByClientName(Host);
                publishBefore = Mgmt.CountByClientName(publishName);
                return consumerBefore == 1 && publishBefore == 1;
            }, 20000, 1000);

            // Durdurulmamış consumer bağlantının kapandığını görüp yeniden bağlanır; önce hepsi durdurulur.
            List<ITestConsumer> all;
            lock (Consumers)
                all = Consumers.ToList();
            Task.WaitAll(all.Select(c => c.StopConsume()).ToArray());

            var watch = Stopwatch.StartNew();
            RabbitMqConnection.Instance.CloseConnections();
            watch.Stop();

            int consumerAfter = -1, publishAfter = -1;
            bool closed = T.WaitUntil(() =>
            {
                consumerAfter = Mgmt.CountByClientName(Host);
                publishAfter = Mgmt.CountByClientName(publishName);
                return consumerAfter == 0 && publishAfter == 0;
            }, 20000, 1000);
            // Kapanan bağlantıyı gören bir consumer yeniden bağlanacak olsaydı (10 sn) bu sürede bağlanırdı.
            Thread.Sleep(15000);
            int consumerLater = Mgmt.CountByClientName(Host), publishLater = Mgmt.CountByClientName(publishName);
            T.Check("S11 CloseConnections: consumer ve publish baglantilari kapandi ve geri gelmedi",
                consumerBefore == 1 && publishBefore == 1 && closed && consumerLater == 0 && publishLater == 0 && watch.ElapsedMilliseconds < 12000,
                $"once: consumer={consumerBefore} publish={publishBefore}; kapatinca: consumer={consumerAfter} publish={publishAfter}; 15 sn sonra: consumer={consumerLater} publish={publishLater}; CloseConnections suresi={watch.ElapsedMilliseconds} ms");

            bool published = Publisher.PublishWithStatus("it-close-out", new Msg { Id = 2, Kind = "work" });
            int publishReopened = -1;
            T.WaitUntil(() => { publishReopened = Mgmt.CountByClientName(publishName); return publishReopened == 1; }, 20000, 1000);
            T.Check("S11 kapatmadan sonra yapilan publish yeni baglanti acti", published && publishReopened == 1,
                $"publish basarili={published}, '{publishName}' adli baglanti sayisi={publishReopened}");
        }

        // S5: Run-RabbitMqIntegration.ps1 broker'ı durdurup yeniden başlatır. Publish sürekli denenir.
        private static void Scenario5BrokerRestart()
        {
            var got = new ConcurrentDictionary<int, int>();
            var consumer = Start(new RestartConsumer());
            consumer.Handler = (self, m, e) => { got[m.Id] = 1; try { self.Ack(e); } catch { } };

            var records = new List<(int id, bool ok, long ms, DateTime at)>();
            int escaped = 0, state = 0, streak = 0, firstRecoveredId = -1;
            DateTime firstFailAt = DateTime.MaxValue;
            var clock = Stopwatch.StartNew();
            T.Log("IT-PHASE broker-restart READY");

            // Kesinti: publish false döndü ya da 3 sn'den uzun sürdü. Düzelme: publish yeniden 1 sn'nin altında başarılı.
            int id = 0;
            while (clock.Elapsed < TimeSpan.FromSeconds(300))
            {
                id++;
                var watch = Stopwatch.StartNew();
                DateTime at = DateTime.UtcNow;
                bool ok = false;
                try { ok = Publisher.PublishWithStatus(consumer.Queue, new Msg { Id = id, Kind = "work" }); }
                catch (Exception ex) { escaped++; T.Log($"S5 publish exception sizdi: {ex.GetType().Name}"); }
                watch.Stop();
                records.Add((id, ok, watch.ElapsedMilliseconds, at));

                if (state == 0 && (!ok || watch.ElapsedMilliseconds >= 3000)) { state = 1; firstFailAt = at; T.Log($"S5 kesinti goruldu id={id} sonuc={ok} sure={watch.ElapsedMilliseconds} ms"); }
                else if (state == 1 && ok && watch.ElapsedMilliseconds < 1000) { state = 2; firstRecoveredId = id; T.Log($"S5 publish duzeldi id={id}"); }
                if (state == 2)
                {
                    streak = ok ? streak + 1 : 0;
                    if (streak >= 20 && got.Keys.Any(k => k >= firstRecoveredId))
                        break;
                }
                Thread.Sleep(300);
            }

            var failed = records.Where(r => !r.ok).ToList();
            int slowFailed = failed.Count(r => r.ms >= 1900);
            T.Check("S5 broker kapaliyken publish 3 denemeden sonra false dondu, exception sizmadi",
                failed.Count >= 1 && escaped == 0 && slowFailed >= Math.Max(1, failed.Count - 1),
                $"false donen publish={failed.Count}, bunlardan >=1900 ms suren (3 deneme)={slowFailed}, sureler(ms)=[{string.Join(",", failed.Select(r => r.ms))}], sizan exception={escaped}");
            T.Check("S5 broker donunce publish kendiliginden duzeldi", state == 2 && streak >= 20,
                $"durum={(state == 0 ? "kesinti gorulmedi" : state == 1 ? "duzelmedi" : "duzeldi")}, duzeldikten sonra ardisik basarili publish={streak}, toplam publish={records.Count}");

            bool consumerBack = firstRecoveredId > 0 && T.WaitUntil(() => got.Keys.Any(k => k >= firstRecoveredId), 90000);
            T.Check("S5 broker donunce consumer kendiliginden dinlemeye dondu", consumerBack, $"duzelme sonrasi publish edilen mesaj tuketildi={consumerBack}");

            // Onay (publisher confirm) kullanılmadığı için kesintiden hemen önce yazılan mesajın broker'a ulaştığı bilinemez; son 3 sn ayrı sayılır.
            var sure = records.Where(r => r.ok && r.at < firstFailAt.AddSeconds(-3) || r.ok && r.id >= firstRecoveredId && firstRecoveredId > 0).Select(r => r.id).ToList();
            var unsure = records.Where(r => r.ok && r.at >= firstFailAt.AddSeconds(-3) && r.at < firstFailAt).Select(r => r.id).ToList();
            bool noneLost = T.WaitUntil(() => sure.All(got.ContainsKey), 60000);
            T.Check("S5 basarili publish'ler kaybolmadi", noneLost,
                $"kesin basarili publish={sure.Count}, tuketilen={sure.Count(got.ContainsKey)}; kesintiden hemen onceki (belirsiz) {unsure.Count} mesajdan tuketilen={unsure.Count(got.ContainsKey)}");

            string publishName = Host + "-publish";
            int count = -1, stable = 0;
            T.WaitUntil(() => { count = Mgmt.CountByClientName(publishName); stable = count == 1 ? stable + 1 : 0; return stable >= 3; }, 30000, 2000);
            T.Check("S5 broker donunce tek publish baglantisi var", count == 1, $"'{publishName}' adli baglanti sayisi={count}");
        }
    }
}
