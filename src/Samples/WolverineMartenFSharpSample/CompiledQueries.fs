namespace WolverineMartenFSharpSample

open System
open System.Collections.Generic
open System.Linq
open System.Linq.Expressions
open Marten
open Marten.Linq
open Wolverine.Http

// GH-6887: Marten compiled queries written in F#, returned from Wolverine.Http endpoints that stream their JSON straight
// to the response (UseMartenCompiledQueryResultPolicy())

// begin-snippet: sample_fsharp_compiled_query_endpoints
/// F# writes a lambda nested inside an expression tree, like the predicate handed to Where(), as a call that converts an
/// F# quotation when it runs, where C# writes the lambda itself. Marten's LINQ parser only reads the lambda, so this puts
/// the lambda each of those calls builds in its place, and drops the cast F# adds to upcast the query's result
type private CSharpShapedExpression() =
    inherit ExpressionVisitor()

    override this.VisitMethodCall(node: MethodCallExpression) =
        if node.Method.DeclaringType.FullName = "Microsoft.FSharp.Linq.RuntimeHelpers.LeafExpressionConverter"
           && node.Method.Name = "QuotationToLambdaExpression" then
            let lambda = Expression.Lambda(node).Compile().DynamicInvoke() :?> Expression
            Expression.Quote(this.Visit lambda) :> Expression
        else
            base.VisitMethodCall node

    override this.VisitUnary(node: UnaryExpression) =
        if node.NodeType = ExpressionType.Convert && not node.Type.IsValueType
           && node.Type.IsAssignableFrom node.Operand.Type then
            this.Visit node.Operand
        else
            base.VisitUnary node

/// F# turns a lambda into a LINQ expression tree only where a method parameter asks for one, and QueryIs() returns
/// the tree, so a compiled query hands its lambda to this
type CompiledQueries =
    static member Of<'TDoc, 'TOut>(query: Expression<Func<IMartenQueryable<'TDoc>, 'TOut>>) =
        CSharpShapedExpression().Visit query :?> Expression<Func<IMartenQueryable<'TDoc>, 'TOut>>

/// Every product with this name
type ProductsNamedQuery() =
    member val Name = "" with get, set

    interface ICompiledListQuery<Product> with
        member this.QueryIs() =
            CompiledQueries.Of(fun (q: IMartenQueryable<Product>) ->
                q.Where(fun p -> p.Name = this.Name) :> IEnumerable<Product>)

/// The product with this id, or nothing
type ProductByIdQuery() =
    member val Id = Guid.Empty with get, set

    interface ICompiledQuery<Product, Product> with
        member this.QueryIs() =
            CompiledQueries.Of(fun (q: IMartenQueryable<Product>) -> q.FirstOrDefault(fun p -> p.Id = this.Id))

/// How many products there are
type ProductCountQuery() =
    interface ICompiledQuery<Product, int> with
        member this.QueryIs() = CompiledQueries.Of(fun (q: IMartenQueryable<Product>) -> q.Count())

type ProductQueryEndpoints =
    /// A JSON array, streamed from the database
    [<WolverineGet("/fsharp/products/named/{name}")>]
    static member Named(name: string) = ProductsNamedQuery(Name = name)

    /// One JSON document, or a 404 when there is none
    [<WolverineGet("/fsharp/products/{id}")>]
    static member ById(id: Guid) = ProductByIdQuery(Id = id)

    /// A number, written as text
    [<WolverineGet("/fsharp/products/count")>]
    static member Count() = ProductCountQuery()
// end-snippet
