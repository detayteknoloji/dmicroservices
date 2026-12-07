using DMicroservices.RabbitMq.Base;
using Xunit;

namespace DMicroservices.RabbitMq.UnitTests
{
    [Collection("RabbitMq")]
    public class ConnectionCloseTests : RabbitMqTestBase
    {
        [Fact]
        public void CloseConnections_ClosesConsumerAndPublishConnections()
        {
            var connections = new FakeConnections();

            RabbitMqConnection.Instance.CloseConnections();

            Assert.Equal(1, connections.Count("consumer:IConnection.Abort"));
            Assert.Equal(1, connections.Count("publish:IConnection.Abort"));
        }
    }
}
