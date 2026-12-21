using System.Runtime.CompilerServices;
using Wolverine.Attributes;

[assembly: ExcludeFromServiceCapabilities]

[assembly: InternalsVisibleTo("PersistenceTests")]
[assembly: InternalsVisibleTo("SqlServerTests")]
[assembly: InternalsVisibleTo("MySqlTests")]
[assembly: InternalsVisibleTo("PostgresqlTests")]
[assembly: InternalsVisibleTo("MartenTests")]
[assembly: InternalsVisibleTo("PolecatTests")]
[assembly: InternalsVisibleTo("SqliteTests")]
[assembly: InternalsVisibleTo("Wolverine.Oracle")]
[assembly: InternalsVisibleTo("OracleTests")]
[assembly: InternalsVisibleTo("Wolverine.ComplianceTests")]
[assembly: InternalsVisibleTo("DynamicProxyGenAssembly2")] // Castle Core proxies for NSubstitute
// GH-5144: the document store integrations share the outbox commit sequence in Wolverine.RDBMS.Outbox
[assembly: InternalsVisibleTo("Wolverine.Marten")]
[assembly: InternalsVisibleTo("Wolverine.Polecat")]
[assembly: InternalsVisibleTo("Wolverine.Fisher")]
[assembly: InternalsVisibleTo("FisherTests")]
// GH-5814: the NServiceBus interop transports share CaseSensitiveQueueLookup
[assembly: InternalsVisibleTo("Wolverine.Postgresql")]
[assembly: InternalsVisibleTo("Wolverine.SqlServer")]
// GH-6777: the queue listeners share PoppedBatch
[assembly: InternalsVisibleTo("Wolverine.MySql")]
[assembly: InternalsVisibleTo("Wolverine.Sqlite")]
// GH-6429: the EF Core saga count reads a missing saga table as no open sagas, the way the lightweight saga storage does
[assembly: InternalsVisibleTo("Wolverine.EntityFrameworkCore")]
// GH-6818: the incoming materializer benchmark measures the page reader's shared destination cache
[assembly: InternalsVisibleTo("Benchmarks")]
