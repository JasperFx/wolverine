using Weasel.Core;
using Weasel.Core.Migrations;

namespace Wolverine.RDBMS;

public abstract partial class MessageDatabase<T> : IFeatureSchema
{
    void IFeatureSchema.WritePermissions(Migrator rules, TextWriter writer)
    {
        // Nothing
    }

    IEnumerable<Type> IFeatureSchema.DependentTypes()
    {
        yield break;
    }

    // GH-6137: every migration of the store reads its objects from here, and never drops what they do not declare
    public ISchemaObject[] Objects => AddOnlyStoreSchema.AddOnly(AllObjects());

    Type IFeatureSchema.StorageType => GetType();

    public override IFeatureSchema[] BuildFeatureSchemas()
    {
        return [this];
    }
}