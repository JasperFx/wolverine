using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using Wolverine.Configuration;
using Wolverine.Persistence.Sagas;
using Wolverine.Runtime;
using Wolverine.Runtime.Handlers;

namespace Wolverine.Persistence;

/// <summary>
/// Marks a return value as potentially modifying the wrapped entity in the underlying persistence
/// </summary>
/// <typeparam name="T"></typeparam>
public interface IStorageAction<T> : ISideEffectAware
{
    StorageAction Action { get; }
    T Entity { get; }

    static Frame ISideEffectAware.BuildFrame(IChain chain, Variable variable, GenerationRules rules, IServiceContainer container)
    {
        if (rules.TryFindPersistenceFrameProvider(container, typeof(T), out var provider))
        {
            provider.ApplyTransactionSupport(chain, container, typeof(T));

            // GH-4613: DetermineStorageActionFrame wants the ACTION -- it becomes the
            // IStorageAction<T> argument of the provider's applier -- so pass the variable itself. An
            // EntityVariable here rewrites the usage to "x.Entity" and the type to T, which does not
            // compile. Unreachable for Wolverine's own Insert<T>/Update<T>/Store<T>/Delete<T> (each
            // declares its own BuildFrame) and for a variable typed exactly IStorageAction<T> (Storage
            // .TryApply handles that one), but a user-defined type implementing IStorageAction<T> lands
            // here.
            return StampSagaLastModifiedFrame.ForStorageAction(typeof(T), variable,
                provider.DetermineStorageActionFrame(typeof(T), variable, container), throughHelper: true).WrapIfNotNull(variable);
        }

        throw new NoMatchingPersistenceProviderException(typeof(T));
    }
}

/// <summary>
/// Special side effect return type for Wolverine when you want to carry out zero
/// to many storage actions of the same entity type
/// </summary>
/// <typeparam name="T"></typeparam>
public class UnitOfWork<T> : List<IStorageAction<T>>, ISideEffectAware
{
    /// <summary>
    /// "Upsert" an entity. Note that not every persistence tool natively supports
    /// upsert operations
    /// </summary>
    /// <param name="entity"></param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    public UnitOfWork<T> Store(T entity)
    {
        Add(Storage.Store(entity));
        return this;
    }

    /// <summary>
    /// "Insert" a new entity to the underlying persistence mechanism
    /// </summary>
    /// <param name="entity"></param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    public UnitOfWork<T> Insert(T entity)
    {
        Add(Storage.Insert(entity));
        return this;
    }

    /// <summary>
    /// "Update" the entity into the underlying persistence mechanism
    /// </summary>
    /// <param name="entity"></param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    public UnitOfWork<T> Update(T entity)
    {
        Add(Storage.Update(entity));
        return this;
    }

    /// <summary>
    /// "Delete" the entity in the underlying persistence mechanism
    /// </summary>
    /// <param name="entity"></param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    public UnitOfWork<T> Delete(T entity)
    {
        Add(Storage.Delete(entity));
        return this;
    }
    
    public static Frame BuildFrame(IChain chain, Variable variable, GenerationRules rules, IServiceContainer container)
    {
        if (rules.TryFindPersistenceFrameProvider(container, typeof(T), out var provider))
        {
            provider.ApplyTransactionSupport(chain, container, typeof(T));

            // GH-4629: let a provider apply the whole unit of work at once when it can beat the
            // per-action loop below -- EF Core batches the Store existence checks into one query
            // rather than one FindAsync per entity.
            if (provider.TryBuildUnitOfWorkFrame(typeof(T), variable, container, out var bulk))
            {
                return StampSagaLastModifiedFrame.ForStorageAction(typeof(T), variable, bulk, throughHelper: true)
                    .WrapIfNotNull(variable);
            }

            var element = new Variable(typeof(T), "item_of_" + variable.Usage);
            var inner = provider.DetermineStorageActionFrame(typeof(T), element, container);

            return StampSagaLastModifiedFrame.ForStorageAction(typeof(T), variable,
                new ForEachStorageActionFrame(variable, element, inner), throughHelper: true).WrapIfNotNull(variable);
        }

        throw new NoMatchingPersistenceProviderException(typeof(T));
    }
}

internal class ForEachStorageActionFrame : Frame
{
    private readonly Variable _collection;
    private readonly Variable _element;
    private readonly Frame _inner;
    
    public ForEachStorageActionFrame(Variable collection, Variable element, Frame inner) : base(inner.IsAsync)
    {
        _collection = collection;
        _element = element;
        _inner = inner;
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        yield return _collection;
        foreach (var inner in _inner.FindVariables(chain))
        {
            yield return inner;
        }
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.Write($"BLOCK:foreach (var {_element.Usage} in {_collection.Usage})");
        _inner.GenerateCode(method, writer);
        writer.FinishBlock();
        
        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        // GH-6753. A handler returning IEnumerable<IStorageAction<T>>: apply each one
        writer.Write($"BLOCK:for {_element.Usage} in {_collection.FSharpUsage} do");
        _inner.GenerateFSharpCode(method, writer);
        writer.FinishBlock();

        Next?.GenerateFSharpCode(method, writer);
    }
}