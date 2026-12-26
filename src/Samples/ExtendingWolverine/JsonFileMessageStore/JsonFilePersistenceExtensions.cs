using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Persistence.Durability;

namespace JsonFileMessageStore;

#region sample_json_file_persistence_extensions

public static class JsonFilePersistenceExtensions
{
    /// <summary>
    /// Keep Wolverine's durable inbox, outbox and node information in a JSON file. An example, not for production!
    /// </summary>
    public static WolverineOptions PersistMessagesWithJsonFile(this WolverineOptions options, string path)
    {
        options.Services.AddSingleton(new JsonFileDatabase(path));

        // This is all it takes. Wolverine uses whichever IMessageStore it finds
        options.Services.AddSingleton<IMessageStore, JsonFileMessageStore>();

        return options;
    }
}

#endregion
