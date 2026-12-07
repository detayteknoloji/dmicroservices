using DMicroservices.RabbitMq.Model;
using DMicroservices.Utils.Logger;
using RabbitMQ.Client;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DMicroservices.Utils.Exceptions;

namespace DMicroservices.RabbitMq.Base
{
    /// <summary>
    /// Rabbitmq bağlantı backend classı
    /// </summary>
    public class RabbitMqConnection
    {
        #region Singleton Section
        private static readonly Lazy<RabbitMqConnection> _instance = new Lazy<RabbitMqConnection>(() => new RabbitMqConnection());


        public static RabbitMqConnection Instance => _instance.Value;
        #endregion

        #region Constructor

        /// <summary>
        /// Constructor
        /// </summary>
        public RabbitMqConnection()
        {
        }

        #endregion

        #region Properties

        private static readonly object _lockObj = new object();

        private const int PublishChannelTryCount = 3;
        private static readonly TimeSpan PublishChannelRetryDelay = TimeSpan.FromSeconds(1);

        /// <summary>
        /// Bir bağlantının kapanması için beklenen en uzun süre; dolunca soket doğrudan kapatılır.
        /// </summary>
        private static readonly TimeSpan ConnectionCloseTimeout = TimeSpan.FromSeconds(5);

        public IConnection Connection { get; set; }

        private ConcurrentDictionary<ConnectionType, IConnection> ConnectionList { get; set; } = new ConcurrentDictionary<ConnectionType, IConnection>();

        public bool IsConnected => Connection is { IsOpen: true };

        #endregion

        #region Method

        /// <summary>
        /// Rabbitmq bağlantısı oluşturup döner
        /// </summary>
        /// <returns></returns>
        public IConnection GetConnection()
        {
            if (IsConnected)
                return Connection;
            try
            {
                lock (_lockObj)
                {
                    string hostName = Environment.GetEnvironmentVariable("HOSTNAME");
                    if (string.IsNullOrEmpty(hostName))
                    {
                        hostName = Environment.GetEnvironmentVariable("COMPUTERNAME");
                    }
                    if (IsConnected)
                        return Connection;
                    ConnectionFactory connectionFactory = new ConnectionFactory
                    {
                        Uri = new Uri(Environment.GetEnvironmentVariable("RABBITMQ_URI")),
                        AutomaticRecoveryEnabled = false,
                        ClientProvidedName = hostName
                    };
                    IConnection replacedConnection = Connection;
                    Connection = connectionFactory.CreateConnection();
                    Connection.ConnectionShutdown += (sender, args) =>
                    {
                        if (args.ReplyCode != 200)
                        {
                            ElasticLogger.Instance.ErrorSpecificIndexFormat(new Exception($"{args}"), "RabbitMQ/ConnectionShutdown", ConstantString.RABBITMQ_INDEX_FORMAT);
                        }
                    };
                    CloseReplacedConnection(replacedConnection);
                    return Connection;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine(ex.Message);
                ElasticLogger.Instance.ErrorSpecificIndexFormat(ex, "RabbitmqConnection", ConstantString.RABBITMQ_INDEX_FORMAT);
                throw;
            }
        }

        public IConnection GetConnection(ConnectionType connectionType)
        {
            if (ConnectionList.TryGetValue(connectionType, out IConnection connectionObject) && connectionObject.IsOpen)
                return connectionObject;
            try
            {
                lock (_lockObj)
                {
                    string hostName = Environment.GetEnvironmentVariable("HOSTNAME");
                    if (string.IsNullOrEmpty(hostName))
                    {
                        hostName = Environment.GetEnvironmentVariable("COMPUTERNAME");
                    }
                    if (ConnectionList.TryGetValue(connectionType, out IConnection connectionObjectInner) && connectionObjectInner.IsOpen)
                        return connectionObjectInner;

                    ConnectionFactory connectionFactory = new ConnectionFactory
                    {
                        Uri = new Uri(Environment.GetEnvironmentVariable("RABBITMQ_URI")),
                        AutomaticRecoveryEnabled = false,
                        ClientProvidedName = $"{hostName}-{connectionType.ToString().ToLowerInvariant()}"
                    };
                    var connection = connectionFactory.CreateConnection();

                    // kopmuş bağlantının yerine yenisi yazılır
                    ConnectionList[connectionType] = connection;
                    connection.ConnectionShutdown += (sender, args) =>
                    {
                        if (args.ReplyCode != 200)
                        {
                            ElasticLogger.Instance.ErrorSpecificIndexFormat(new Exception($"{args}"), "RabbitMQ/ConnectionShutdown", ConstantString.RABBITMQ_INDEX_FORMAT);
                        }
                    };
                    CloseReplacedConnection(connectionObjectInner);
                    return connection;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine(ex.Message);
                ElasticLogger.Instance.ErrorSpecificIndexFormat(ex, "RabbitmqConnection", ConstantString.RABBITMQ_INDEX_FORMAT);
                return null;
            }
        }

        /// <summary>
        /// Channel oluşturup döner
        /// </summary>
        /// <returns></returns>
        public IModel GetChannel(string queueName, bool durable = true, bool autoDelete = false)
        {
            IModel channel = null;
            IConnection connection = GetConnection();
            try
            {
                channel = connection.CreateModel();
                channel.QueueDeclarePassive(queueName);
            }
            catch
            {
                channel?.Dispose();
                channel = connection.CreateModel();
                try
                {
                    channel.QueueDeclare(queueName, durable, false, autoDelete, null);
                }
                catch
                {
                    channel.Dispose();
                    throw;
                }
            }

            return channel;
        }

        /// <summary>
        /// Channel oluşturup döner
        /// </summary>
        /// <returns></returns>
        public IModel GetChannel(string queueName, byte maxPriority, bool durable = true, bool autoDelete = false)
        {
            IModel channel = null;

            IConnection connection = GetConnection();

            try
            {
                channel = connection.CreateModel();
                channel.QueueDeclarePassive(queueName);
            }
            catch
            {
                channel?.Dispose();
                channel = connection.CreateModel();
                try
                {
                    channel.QueueDeclare(queueName, durable, false, autoDelete, new Dictionary<string, object>()
                    {
                        {"x-max-priority", maxPriority}
                    });
                }
                catch
                {
                    channel.Dispose();
                    throw;
                }
            }

            return channel;
        }

        /// <summary>
        /// Publish bağlantısını döner. Publish kanalları consumerların bağlantısından ayrı bir bağlantıdan açılır.
        /// </summary>
        /// <returns></returns>
        private IConnection GetPublishConnection()
        {
            IConnection connection = GetConnection(ConnectionType.PUBLISH);
            if (connection == null)
                throw new RabbitMqConnectionException();

            return connection;
        }

        /// <summary>
        /// Publish kanalı açılamazsa tekrar dener; başarısız denemeyi loglar ve denemeler arasında bekler.
        /// Yalnızca kanal açma tekrar denenir; mesaj yazıldıktan sonraki hata tekrar denenmez, mesaj iki kez gitmesin.
        /// </summary>
        /// <returns></returns>
        private IModel TryGetPublishChannel(string queueName, Func<IModel> getChannel)
        {
            for (int tryCount = 1; ; tryCount++)
            {
                try
                {
                    return getChannel();
                }
                catch (Exception ex) when (tryCount < PublishChannelTryCount)
                {
                    ElasticLogger.Instance.InfoSpecificIndexFormat($"Publish kanalı açılamadı, tekrar denenecek. Deneme: {tryCount}/{PublishChannelTryCount} Queue: {queueName} Hata: {ex.GetType().Name}: {ex.Message}", ConstantString.RABBITMQ_INDEX_FORMAT);
                    Thread.Sleep(PublishChannelRetryDelay);
                }
            }
        }

        /// <summary>
        /// Publish bağlantısından channel oluşturup döner
        /// </summary>
        /// <returns></returns>
        public IModel GetPublishChannel()
        {
            return TryGetPublishChannel(null, () => GetPublishConnection().CreateModel());
        }

        /// <summary>
        /// Publish bağlantısından channel oluşturup döner
        /// </summary>
        /// <returns></returns>
        public IModel GetPublishChannel(string queueName, bool durable = true, bool autoDelete = false)
        {
            return TryGetPublishChannel(queueName, () =>
            {
                IModel channel = null;
                IConnection connection = GetPublishConnection();
                try
                {
                    channel = connection.CreateModel();
                    channel.QueueDeclarePassive(queueName);
                }
                catch
                {
                    channel?.Dispose();
                    channel = connection.CreateModel();
                    try
                    {
                        channel.QueueDeclare(queueName, durable, false, autoDelete, null);
                    }
                    catch
                    {
                        channel.Dispose();
                        throw;
                    }
                }

                return channel;
            });
        }

        /// <summary>
        /// Publish bağlantısından channel oluşturup döner
        /// </summary>
        /// <returns></returns>
        public IModel GetPublishChannel(string queueName, byte maxPriority, bool durable = true, bool autoDelete = false)
        {
            return TryGetPublishChannel(queueName, () =>
            {
                IModel channel = null;
                IConnection connection = GetPublishConnection();
                try
                {
                    channel = connection.CreateModel();
                    channel.QueueDeclarePassive(queueName);
                }
                catch
                {
                    channel?.Dispose();
                    channel = connection.CreateModel();
                    try
                    {
                        channel.QueueDeclare(queueName, durable, false, autoDelete, new Dictionary<string, object>()
                        {
                            {"x-max-priority", maxPriority}
                        });
                    }
                    catch
                    {
                        channel.Dispose();
                        throw;
                    }
                }

                return channel;
            });
        }

        /// <summary>
        /// Exchange Channel oluşturup döner
        /// </summary>
        /// <returns></returns>
        public IModel GetExchangeChannel(ExchangeContent exchangeContent, string queueName, bool durable, bool autoDelete = false)
        {
            IConnection connection = GetConnection();
            IModel channel = connection.CreateModel();
            try
            {
                channel.ExchangeDeclare(exchangeContent.ExchangeName, exchangeContent.ExchangeType);
                channel.QueueDeclare(queueName, durable, false, autoDelete);
                channel.QueueBind(queueName, exchangeContent.ExchangeName, exchangeContent.RoutingKey, exchangeContent.Headers);
            }
            catch
            {
                channel.Dispose();
                throw;
            }

            return channel;
        }

        /// <summary>
        /// Consumer ve publish bağlantılarını kapatır. Uygulama kapanırken, consumer'lar durdurulduktan sonra çağrılır;
        /// durdurulmamış consumer bağlantının kapandığını görüp yeniden bağlanır.
        /// Sonradan gelen GetConnection / GetChannel / GetPublishChannel çağrısı yeni bağlantı açar.
        /// </summary>
        public void CloseConnections()
        {
            var connections = new List<IConnection>();
            lock (_lockObj)
            {
                if (Connection != null)
                    connections.Add(Connection);
                connections.AddRange(ConnectionList.Values);
            }

            // Kapatma brokerın yanıtını bekler; bağlantı kilidi tutulmadan yapılır.
            foreach (IConnection connection in connections)
                AbortConnection(connection);
        }

        /// <summary>
        /// Yerine yenisi açılan kopuk bağlantıyı kapatır. Yeni bağlantıyı bekleyenleri geciktirmesin diye arka planda yapılır.
        /// </summary>
        private static void CloseReplacedConnection(IConnection connection)
        {
            if (connection == null)
                return;

            Task.Run(() => AbortConnection(connection));
        }

        /// <summary>
        /// Bağlantıyı süre sınırıyla kapatır; süre dolarsa soket doğrudan kapatılır.
        /// Dispose çağrılmaz: Dispose süre sınırı olmadan bağlantının iç döngüsünü bekler, o döngü de çalışan consumer callbackleri bitene kadar dönmez.
        /// </summary>
        private static void AbortConnection(IConnection connection)
        {
            try
            {
                connection.Abort(ConnectionCloseTimeout);
            }
            catch (Exception ex)
            {
                ElasticLogger.Instance.InfoSpecificIndexFormat($"RabbitMQ bağlantısı kapatılamadı. Hata: {ex.GetType().Name}: {ex.Message}", ConstantString.RABBITMQ_INDEX_FORMAT);
            }
        }

        #endregion
    }
}
