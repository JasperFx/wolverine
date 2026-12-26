using JasperFx.Core;
using JasperFx.Events;
using Marten;
using Marten.Events;
using Npgsql;
using ProjectionRolloutRig;

return args.FirstOrDefault() switch
{
    "node" => await Node.RunAsync(args[1..]),
    "run" => await Scenario.RunAsync(args[1..]),
    "cost" => await Cost.RunAsync(),
    _ => usage()
};

static int usage()
{
    Console.WriteLine("ProjectionRolloutRig run [scenario] | cost | node");
    return 2;
}
