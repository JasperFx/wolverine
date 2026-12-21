using Messages;
using Wolverine;
using Wolverine.RabbitMQ;

namespace PingPong.RabbitMqVersion;

public static class RabbitMqVersion
{
    public static void Pinger(WolverineOptions opts)
    {
        #region sample_pinger_with_rabbitmq
        // Connects to a broker at localhost by default,
        // and creates any missing queues
        opts.UseRabbitMq().AutoProvision();

        opts.PublishMessage<Ping>().ToRabbitQueue("pings");
        #endregion
    }

    public static void Ponger(WolverineOptions opts)
    {
        #region sample_ponger_with_rabbitmq
        opts.UseRabbitMq().AutoProvision();

        opts.ListenToRabbitQueue("pings");
        #endregion
    }
}
