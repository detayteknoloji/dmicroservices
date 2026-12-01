using DMicroservices.RabbitMq.Base;
using DMicroservices.RabbitMq.Model;
using DMicroservices.Utils.Logger;
using Newtonsoft.Json;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DMicroservices.RabbitMq.Consumer
{
    /// <summary>
    /// Consuming base
    /// </summary>
    /// <typeparam name="T"></typeparam>
    public abstract class BasicConsumer<T> : IConsumer
    {
        private string _listenQueueName;

        public abstract bool AutoAck { get; }

        public virtual ushort PrefectCount { get; set; }
        public ushort DynamicPrefectCount { get; set; } = 0;

        public virtual byte MaxPriority { get; set; } = 0;
        public virtual bool Durable { get; set; } = true;

        public virtual bool AutoDelete { get; set; } = false;

        public virtual bool WaitSignalCleanup { get; set; } = false;

        public virtual ExchangeContent ExchangeContent { get; set; }

        public virtual Action<T, BasicDeliverEventArgs> DataReceivedAction { get; }

        private bool _consumerListening = false;

        public bool ConsumerListening
        {
            get => _consumerListening;
            set
            {
                _consumerListening = value;
            }
        }

        /// <summary>
        /// Modeli dinlemek için kullanıclan event
        /// </summary>
        private EventingBasicConsumer _eventingBasicConsumer;

        /// <summary>
        /// bu consumer tekrar initialize edilebilir mi?
        /// </summary>
        private bool _dontReinitialize = false;
        private volatile bool _isShutdowning = false;

        /// <summary>
        /// Kapatması en son başlatılan ya da bilerek durdurulan consumer. Aynı consumer'dan sonradan gelen kapanış sinyali yok sayılır.
        /// </summary>
        private volatile EventingBasicConsumer _shutdownConsumer;

        private IModel _rabbitMqChannel;

        /// <summary>
        /// Callback'i o an çalışan mesaj sayısı. Kapanan kanalın callback'i dönmeden consumer yeniden başlatılmaz.
        /// </summary>
        private int _inFlightCount;

        /// <summary>
        /// Teslim edilen mesaj: teslim eden kanal, DeliveryTag ve mesajın durumu.
        /// </summary>
        private sealed class Delivery
        {
            public IModel Channel;
            public ulong DeliveryTag;

            /// <summary>
            /// Mesajın callback'i döndü mü?
            /// </summary>
            public volatile bool CallbackCompleted;

            private int _settled;

            /// <summary>
            /// Mesaj ack'lendi ya da nack'lendi mi?
            /// </summary>
            public bool Settled => Volatile.Read(ref _settled) == 1;

            /// <summary>
            /// Mesajı ack'lenmiş ya da nack'lenmiş olarak işaretler; aynı mesaja ack ve nack'ten yalnız biri gitsin diye tek seferliktir.
            /// Mesaj daha önce işaretlendiyse false döner.
            /// </summary>
            public bool TrySettle() => Interlocked.CompareExchange(ref _settled, 1, 0) == 0;
        }

        /// <summary>
        /// Callback'i çalışan mesaj. Callback içinden başlatılan task'lara ve await sonrasına da akar.
        /// </summary>
        private readonly AsyncLocal<Delivery> _delivery = new AsyncLocal<Delivery>();

        private readonly object _stateChangeLockObject = new object();
        private readonly object _shutdownChangeLockObject = new object();
        private readonly ManualResetEventSlim _shutdownWaitHandle = new ManualResetEventSlim(false);

        protected BasicConsumer()
        {
            var listenQueueAttribute = GetType().GetCustomAttribute<ListenQueueAttribute>();
            if (listenQueueAttribute == null || string.IsNullOrEmpty(listenQueueAttribute.ListenQueue))
            {
                throw new Exception($"{GetType().FullName} sınıfı için ListenQueue attibute zorunludur");
            }

            _listenQueueName = listenQueueAttribute.ListenQueue;
        }


        private void RabbitMqChannelShutdown(EventingBasicConsumer signalConsumer)
        {
            if (_isShutdowning)
                return;
            lock (_shutdownChangeLockObject)
            {
                // Bir kanal kapanışı bu metodu birkaç yerden tetikler (ModelShutdown, ConsumerCancelled).
                // Güncel olmayan ya da kapatması zaten başlatılmış consumer'dan gelen sinyalde ikinci kapatma yapılmaz.
                if (signalConsumer != null && (signalConsumer != _eventingBasicConsumer || signalConsumer == _shutdownConsumer))
                    return;

                // Başlatma hatasının sinyali (null) geldiğinde consumer bu arada başlatılmışsa çalışan consumer kapatılmaz.
                if (signalConsumer == null && ConsumerListening)
                    return;

                _isShutdowning = true;
                EventingBasicConsumer closedConsumer = _eventingBasicConsumer;
                _shutdownConsumer = closedConsumer;
                try
                {
                    ElasticLogger.Instance.InfoSpecificIndexFormat($"Only RabbitMqChannelShutdown Signal", ConstantString.RABBITMQ_INDEX_FORMAT);

                    // IS_RABBIT_SHUTDOWN_CALL_CANCEL parametresi açıksa ve kuyruk üzerindeki WaitSignalCleanup property'si true ise stepExecution üzerindeki işlem bitmeden veya 120 saniye geçmeden kuyruk öldüğünde, tekrar dinlemeye başlamaz, ya StepBase'nin finally bloğu çalışmalı yada 120 saniye geçmiş olmalıdır.
                    bool invokeCancellationToken =
                         !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("IS_RABBIT_SHUTDOWN_CALL_CANCEL"))
                            ? bool.Parse(Environment.GetEnvironmentVariable("IS_RABBIT_SHUTDOWN_CALL_CANCEL"))
                            : false;

                    if (invokeCancellationToken && WaitSignalCleanup)
                        OnShutdownTriggered();

                    try
                    {
                        if (_eventingBasicConsumer is { IsRunning: true })
                            _eventingBasicConsumer.OnCancel(_eventingBasicConsumer.ConsumerTags);
                        _rabbitMqChannel?.Dispose();
                        _rabbitMqChannel = null;
                    }
                    catch (Exception e)
                    {
                        ElasticLogger.Instance.ErrorSpecificIndexFormat(e, $"RabbitMqChannelShutdown Signal Error", ConstantString.RABBITMQ_INDEX_FORMAT);

                        //ignored
                    }

                    Thread.Sleep(TimeSpan.FromSeconds(10));

                    if (invokeCancellationToken && WaitSignalCleanup)
                    {
                        int waitTimeoutSeconds = 120; // 5 dakika sinyal bekleme süresi
                        bool isSignalReceived = _shutdownWaitHandle.Wait(TimeSpan.FromSeconds(waitTimeoutSeconds));

                        if (!isSignalReceived)
                        {
                            ElasticLogger.Instance.InfoSpecificIndexFormat(
                                $"RabbitMqChannelShutdown: Signal beklenirken timeout oluştu! {waitTimeoutSeconds} saniye geçti.",
                                ConstantString.RABBITMQ_INDEX_FORMAT);

                        }

                        // Sinyal alındıysa, resetleyelim çünkü tekrar kullanılacak.
                        _shutdownWaitHandle.Reset();
                    }

                    // Kapanan kanalın callback'i dönmeden consumer yeniden başlatılmaz; iki mesaj aynı consumer nesnesinde aynı anda işlenmesin.
                    WaitInFlightDeliveries();
                }
                finally
                {
                    // Kapatma nasıl biterse bitsin bayrak bırakılır ve yeniden başlatma denenir; bayrak takılı kalırsa sonraki kanal kopmasında consumer bir daha başlamaz.
                    _isShutdowning = false;
                    StartConsume(closedConsumer, true);
                }
            }
        }

        /// <summary>
        /// Shutdown işlemini bekleten sinyali serbest bırakır.
        /// </summary>
        protected void SignalShutdownContinue()
        {
            ElasticLogger.Instance.InfoSpecificIndexFormat(
                        $"RabbitMqCleanup ReceivedSignal: Signal Alındı kilit açıldı.",
                        ConstantString.RABBITMQ_INDEX_FORMAT);
            _shutdownWaitHandle.Set();
        }

        /// <summary>
        /// Çalışan callback'ler dönene kadar bekler. Bekleme RABBIT_DRAIN_TIMEOUT_SECONDS (varsayılan 120) saniyeyi her aştığında uyarı loglar ve ConsumerAlertNotifier'ı çağırır.
        /// </summary>
        private void WaitInFlightDeliveries()
        {
            int drainTimeoutSeconds = 120;
            string drainTimeoutEnv = Environment.GetEnvironmentVariable("RABBIT_DRAIN_TIMEOUT_SECONDS");
            if (!string.IsNullOrEmpty(drainTimeoutEnv) && int.TryParse(drainTimeoutEnv, out int drainTimeoutParsed) && drainTimeoutParsed > 0)
                drainTimeoutSeconds = drainTimeoutParsed;

            int drainWaitedSeconds = 0;
            while (Volatile.Read(ref _inFlightCount) > 0)
            {
                Thread.Sleep(TimeSpan.FromSeconds(1));
                drainWaitedSeconds++;

                if (drainWaitedSeconds % drainTimeoutSeconds == 0 && Volatile.Read(ref _inFlightCount) > 0)
                {
                    string drainAlertMessage = $"RabbitMqChannelShutdown: Drain timeout! {drainWaitedSeconds} saniye geçti, in-flight delivery hala bitmedi. Delivery tamamlanmadan kuyruk yeniden dinlenmeyecek! Queue: {_listenQueueName}";
                    ElasticLogger.Instance.InfoSpecificIndexFormat(drainAlertMessage, ConstantString.RABBITMQ_INDEX_FORMAT);

                    try
                    {
                        ConsumerAlertNotifier.DrainTimeoutAlert?.Invoke(_listenQueueName, drainAlertMessage);
                    }
                    catch (Exception alertEx)
                    {
                        ElasticLogger.Instance.ErrorSpecificIndexFormat(alertEx, $"RabbitMqChannelShutdown: Drain timeout alarmı iletilemedi! Queue: {_listenQueueName}", ConstantString.RABBITMQ_INDEX_FORMAT);
                    }
                }
            }
        }

        private void DocumentConsumerOnReceived(object sender, BasicDeliverEventArgs e)
        {
            IModel deliveryChannel = ((EventingBasicConsumer)sender).Model;

            // Teslim eden kanal kapandıysa broker mesajı kuyruğa geri koymuştur; mesaj işlenmez, yeni kanaldan tekrar gelir.
            // Otomatik ack'te mesaj kuyruğa dönmediği için işlenir.
            if (!AutoAck && !deliveryChannel.IsOpen)
            {
                ElasticLogger.Instance.InfoSpecificIndexFormat($"Mesaj işlenmedi: teslim eden kanal kapanmış, mesaj tekrar gelecek. Queue: {_listenQueueName} DeliveryTag: {e.DeliveryTag}", ConstantString.RABBITMQ_INDEX_FORMAT);
                return;
            }

            Interlocked.Increment(ref _inFlightCount);
            var delivery = new Delivery { Channel = deliveryChannel, DeliveryTag = e.DeliveryTag };
            _delivery.Value = delivery;
            string jsonData = null;
            try
            {
                jsonData = Encoding.UTF8.GetString(e.Body.ToArray());
                var parsedData = JsonConvert.DeserializeObject<T>(jsonData);
                DataReceivedAction(parsedData, e);
            }
            catch (Exception ex)
            {
                ElasticLogger.Instance.ErrorSpecificIndexFormat(ex, $"DocumentConsumer generic data received exception: {ex.Message}, ConsumerTag {e?.ConsumerTag}", ConstantString.RABBITMQ_INDEX_FORMAT, new System.Collections.Generic.Dictionary<string, object>() { { "Data:", jsonData } });
                // Otomatik ack'li ya da zaten ack'lenmiş / nack'lenmiş mesaja nack atılmaz; broker kanalı 406 ile kapatır.
                if (!AutoAck && deliveryChannel.IsOpen && delivery.TrySettle())
                    deliveryChannel.BasicNack(e.DeliveryTag, false, false);
            }
            finally
            {
                delivery.CallbackCompleted = true;
                _delivery.Value = null;
                Interlocked.Decrement(ref _inFlightCount);
            }
        }

        protected void BasicAck(ulong deliveryTag, bool multiple)
        {
            // Otomatik ack'li consumer'da mesaj teslimde ack'lenmiştir; yeniden ack atılırsa broker kanalı 406 ile kapatır.
            if (AutoAck)
                return;

            // Ack, mesajı teslim eden kanala atılır. O kanal kapandıysa mesaj kuyruğa dönmüştür, ack atılmaz.
            // Çağrı o mesajın callback akışından gelmiyorsa güncel kanal kullanılır.
            Delivery delivery = _delivery.Value;
            bool ownDelivery = delivery != null && delivery.DeliveryTag == deliveryTag;

            if (ownDelivery && delivery.Settled)
            {
                // Mesaj zaten ack'lenmiş ya da nack'lenmiş; aynı mesaja ikinci ack atılmaz.
                // DeliveryTag her kanalda 1'den başlar: callback bitmiş ve kanal yenilenmişse çağrı bu mesaj için değil,
                // bu akışın (ör. callback'te başlatılmış uzun ömürlü işçi) yeni kanaldaki aynı numaralı mesajı içindir; güncel kanala gider.
                if (!delivery.CallbackCompleted || delivery.Channel == _rabbitMqChannel)
                    return;

                ownDelivery = false;
            }

            IModel channel = ownDelivery ? delivery.Channel : _rabbitMqChannel;
            if (channel == null)
                return;

            if (!channel.IsOpen)
            {
                ElasticLogger.Instance.InfoSpecificIndexFormat($"Ack atılmadı: kanal kapanmış, mesaj tekrar gelecek. Queue: {_listenQueueName} DeliveryTag: {deliveryTag}", ConstantString.RABBITMQ_INDEX_FORMAT);
                return;
            }

            // Aynı mesaja eşzamanlı gelen ikinci ack ya da nack ile yarışta yalnız biri gider.
            if (ownDelivery && !delivery.TrySettle())
                return;

            channel.BasicAck(deliveryTag, multiple);
        }

        protected EventingBasicConsumer GetCurrentConsumer()
        {
            return _eventingBasicConsumer;
        }

        public Task StartConsume()
        {
            return StartConsume(null, false);
        }

        /// <summary>
        /// Consumer'ı başlatır. restart true ise çağrı, kapatılan consumer'ın (closedConsumer) yerine yenisini başlatmak içindir;
        /// kapatma sürerken consumer durdurulduysa ya da yeniden başlatıldıysa hiçbir şey yapmaz.
        /// </summary>
        private Task StartConsume(EventingBasicConsumer closedConsumer, bool restart)
        {
            return Task.Run(() =>
            {
                Debug.WriteLine($"Consumer {_listenQueueName} start requested. Status: New");
                lock (_stateChangeLockObject)
                {
                    Debug.WriteLine($"Consumer {_listenQueueName} start process started. Status: Pending");
                    if (restart)
                    {
                        // Kapatma sürerken consumer yeniden başlatıldıysa çalışan consumer'a dokunulmaz.
                        if (ConsumerListening && _eventingBasicConsumer != closedConsumer && IsConsuming())
                            return;

                        ConsumerListening = false;

                        // Kapatma sürerken consumer durdurulduysa yeniden başlatılmaz.
                        if (_dontReinitialize)
                            return;
                    }
                    else
                    {
                        // Açıkça başlatılan consumer, kanalı koparsa yeniden bağlanır.
                        _dontReinitialize = false;
                    }

                    if (ConsumerListening)
                    {
                        Debug.WriteLine($"Consumer {_listenQueueName} start process started. Status: Already Listening");
                        return;
                    }

                    try
                    {
                        if (string.IsNullOrEmpty(_listenQueueName))
                        {
                            ElasticLogger.Instance.InfoSpecificIndexFormat("Consumer QueueName was null",
                                ConstantString.RABBITMQ_INDEX_FORMAT);
                        }

                        // Önceki başlatmadan açık kalmış kanal varsa üstüne yazılmadan kapatılır.
                        CloseChannel();

                        if (ExchangeContent != null)
                        {
                            if (ExchangeContent.RoutingKey == null ||
                                string.IsNullOrEmpty(ExchangeContent.ExchangeName) ||
                                string.IsNullOrEmpty(ExchangeContent.ExchangeType))
                                throw new Exception("ExchangeContent contains null object(s)!");
                            _rabbitMqChannel =
                                RabbitMqConnection.Instance.GetExchangeChannel(ExchangeContent, _listenQueueName, Durable, AutoDelete);
                        }
                        else
                        {
                            _rabbitMqChannel = MaxPriority > 0
                                ? RabbitMqConnection.Instance.GetChannel(_listenQueueName, MaxPriority, Durable, AutoDelete)
                                : RabbitMqConnection.Instance.GetChannel(_listenQueueName, Durable, AutoDelete);
                        }

                        if (PrefectCount != 0 && DynamicPrefectCount == 0)
                            _rabbitMqChannel.BasicQos(0, PrefectCount, false);
                        else if (DynamicPrefectCount != 0)
                            _rabbitMqChannel.BasicQos(0, DynamicPrefectCount, false);

                        _eventingBasicConsumer = new EventingBasicConsumer(_rabbitMqChannel);
                        _eventingBasicConsumer.Received += DocumentConsumerOnReceived;

                        _eventingBasicConsumer.ConsumerCancelled += (sender, args) =>
                        {
                            ElasticLogger.Instance.ErrorSpecificIndexFormat(
                                   new Exception($"{args} Queue: {_listenQueueName}"), "RabbitMQ/ConsumerCancelled",
                                   ConstantString.RABBITMQ_INDEX_FORMAT);
                            Task.Run(() => { RabbitMqChannelShutdown(sender as EventingBasicConsumer); });
                        };

                        EventingBasicConsumer channelConsumer = _eventingBasicConsumer;
                        _rabbitMqChannel.BasicConsume(_listenQueueName, AutoAck, _eventingBasicConsumer);
                        _rabbitMqChannel.ModelShutdown += (sender, args) =>
                        {
                            if (args.ReplyCode != 200)
                            {
                                ElasticLogger.Instance.ErrorSpecificIndexFormat(
                                    new Exception($"{args} Queue: {_listenQueueName}"), "RabbitMQ/ModelShutdown",
                                    ConstantString.RABBITMQ_INDEX_FORMAT);
                                Task.Run(() => { RabbitMqChannelShutdown(channelConsumer); });
                            }
                        };

                        ConsumerListening = true;
                    }
                    catch (RabbitMQClientException connectionException)
                    {
                        if (!ConsumerListening)
                        {
                            Task.Run(() => { RabbitMqChannelShutdown(null); });
                        }
                        ElasticLogger.Instance.ErrorSpecificIndexFormat(connectionException, $"RabbitMQ Connection Exception! Queue: {_listenQueueName}", ConstantString.RABBITMQ_INDEX_FORMAT);
                    }
                    catch (Exception ex)
                    {
                        //try connect if not connected.
                        if (!ConsumerListening)
                        {
                            Task.Run(() => { RabbitMqChannelShutdown(null); });
                        }
                        ElasticLogger.Instance.ErrorSpecificIndexFormat(ex, $"RabbitMQ/RabbitmqConsumer Error! Queue: {_listenQueueName}", ConstantString.RABBITMQ_INDEX_FORMAT);
                    }
                }
                Debug.WriteLine($"Consumer {_listenQueueName} start completed. Status: Success");
            });
        }

        public void ChangePrefetchCount(ushort prefetchCount)
        {
            DynamicPrefectCount = prefetchCount;

            StopConsume().Wait();
            StartConsume().Wait();
        }

        public Task StopConsume()
        {
            return Task.Run(() =>
            {
                Debug.WriteLine($"Consumer {_listenQueueName} stop requested.");
                lock (_stateChangeLockObject)
                {
                    Debug.WriteLine($"Consumer {_listenQueueName} stop process started.");

                    // Consumer dinlemiyorken (yeniden bağlanma döngüsünde) de durdurma geçerlidir: döngü consumer'ı yeniden başlatmaz.
                    _dontReinitialize = true;

                    if (!ConsumerListening)
                        return;

                    EventingBasicConsumer consumer = _eventingBasicConsumer;

                    // Bilerek durdurulan consumer'ın iptal ve kanal kapanış sinyalleri kapatma / yeniden başlatma tetiklemez.
                    _shutdownConsumer = consumer;

                    // Tüketim broker'da iptal edilir; bekleme süresince broker yeni mesaj teslim etmez.
                    CancelOnBroker(consumer);

                    // Elle ack'te callback'e verilmeyen mesaj kanal kapanınca kuyruğa döner; yeni mesaj işlenmeye başlanmaz.
                    // Otomatik ack'te teslim edilmiş mesaj kuyruğa dönmez; bekleme süresince işlenmeye devam eder.
                    if (!AutoAck && consumer != null)
                        consumer.Received -= DocumentConsumerOnReceived;

                    Thread.Sleep(TimeSpan.FromSeconds(15));

                    if (consumer != null)
                        consumer.Received -= DocumentConsumerOnReceived;
                    CloseChannel();
                    ConsumerListening = false;
                    Debug.WriteLine($"Consumer {_listenQueueName} stop completed.");
                }
            });
        }

        /// <summary>
        /// Consumer'ın tüketimini broker'da iptal eder. Kanal kapalıysa ya da iptal hata verirse durdurma, kanal kapatılarak devam eder.
        /// </summary>
        private void CancelOnBroker(EventingBasicConsumer consumer)
        {
            IModel channel = consumer?.Model;
            if (channel == null || !channel.IsOpen)
                return;

            foreach (string consumerTag in consumer.ConsumerTags)
            {
                try
                {
                    channel.BasicCancel(consumerTag);
                }
                catch (Exception e)
                {
                    ElasticLogger.Instance.InfoSpecificIndexFormat($"Consumer iptal edilemedi, kanal kapatılarak devam edilecek. Queue: {_listenQueueName} ConsumerTag: {consumerTag} Hata: {e.GetType().Name}: {e.Message}", ConstantString.RABBITMQ_INDEX_FORMAT);
                }
            }
        }

        /// <summary>
        /// Kanalı bilerek kapatır. Kapanışın consumer'a düşen sinyali (ConsumerCancelled) kapatma / yeniden başlatma tetiklemesin diye consumer önce işaretlenir.
        /// </summary>
        private void CloseChannel()
        {
            IModel channel = _rabbitMqChannel;
            if (channel == null)
                return;

            _shutdownConsumer = _eventingBasicConsumer;
            _rabbitMqChannel = null;
            channel.Dispose();
        }

        /// <summary>
        /// Güncel consumer broker'da tüketiyor mu: kanalı açık ve tüketimi iptal edilmemiş.
        /// </summary>
        private bool IsConsuming()
        {
            return _rabbitMqChannel is { IsOpen: true } && _eventingBasicConsumer is { IsRunning: true };
        }

        public string GetListenQueueName()
        {
            return _listenQueueName;
        }

        protected void OnShutdownTriggered()
        {
            try
            {
                var currentType = this.GetType();

                var tokenSourceField = currentType.GetField("CancellationTokenSource", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (tokenSourceField != null)
                {
                    var tokenSourceObj = tokenSourceField.GetValue(this) as CancellationTokenSource;
                    tokenSourceObj?.Cancel();
                    ElasticLogger.Instance.InfoSpecificIndexFormat($"CancellationTokenSource canceled (field) in {currentType.Name}", ConstantString.RABBITMQ_INDEX_FORMAT);
                }
                else
                {
                    var tokenSourceProperty = currentType.GetProperty("CancellationTokenSource", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (tokenSourceProperty != null)
                    {
                        var tokenSourceObj = tokenSourceProperty.GetValue(this) as CancellationTokenSource;
                        tokenSourceObj?.Cancel();
                        ElasticLogger.Instance.InfoSpecificIndexFormat($"CancellationTokenSource canceled (property) in {currentType.Name}", ConstantString.RABBITMQ_INDEX_FORMAT);
                    }
                }
            }
            catch (Exception ex)
            {
                ElasticLogger.Instance.Error(ex, "OnShutdownTriggered method error!");
            }
        }
    }
}
