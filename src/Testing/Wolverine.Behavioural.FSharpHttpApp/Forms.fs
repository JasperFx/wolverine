namespace WolverineBehaviouralFSharpHttpApp

open System
open System.Collections.Generic
open System.Threading.Tasks
open JasperFx.CodeGeneration
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Mvc
open Wolverine.Http
open Wolverine.Http.CodeGen
open Wolverine.Http.ContentNegotiation

// GH-6893: form and file binding, content negotiation, a service sourced from HttpContext.RequestServices, and the
// WriteContentType / WriteContentLength frames, all rendered as F#

// begin-snippet: sample_fsharp_from_form_record
/// A [<CLIMutable>] record binds from the form through its record constructor
[<CLIMutable>]
type SignupForm =
    { Name: string
      Age: int
      Tags: string[]
      Scores: int[]
      Lucky: List<int>
      Badge: IFormFile }

type SignupEndpoint =
    [<WolverinePost("/fsharp/forms/signup")>]
    static member Post([<FromForm>] form: SignupForm) =
        let badge = if isNull form.Badge then "none" else $"{form.Badge.FileName}:{form.Badge.Length}"
        $"{form.Name}|{form.Age}|{String.Join(',', form.Tags)}|{String.Join(',', form.Scores)}|{String.Join(',', form.Lucky)}|{badge}"
// end-snippet

/// A class with settable properties binds each property from the form
type ProfileForm() =
    member val Title = "" with get, set
    member val Notes: string[] = [||] with get, set
    member val Ranks: int[] = [||] with get, set
    member val Codes = List<int>() with get, set
    member val Avatar: IFormFile = null with get, set
    member val Attachments: IFormFileCollection = null with get, set

type ProfileEndpoint =
    [<WolverinePost("/fsharp/forms/profile")>]
    static member Post([<FromForm>] form: ProfileForm) =
        let avatar = if isNull form.Avatar then "none" else form.Avatar.FileName
        let attachments = if isNull form.Attachments then 0 else form.Attachments.Count
        $"{form.Title}|{String.Join(',', form.Notes)}|{String.Join(',', form.Ranks)}|{String.Join(',', form.Codes)}|{avatar}|{attachments}"

// begin-snippet: sample_fsharp_form_files
type FileEndpoints =
    /// One named file
    [<WolverinePost("/fsharp/files/one")>]
    static member PostOne(document: IFormFile) = $"{document.FileName}:{document.Length}"

    /// Every file of the request
    [<WolverinePost("/fsharp/files/many")>]
    static member PostMany(files: IFormFileCollection) =
        String.Join(",", files |> Seq.map (fun file -> file.FileName))
// end-snippet

type Shipment = { Id: int; Carrier: string }

// begin-snippet: sample_fsharp_content_negotiation
/// [Writes] methods picked by the Accept header, falling back to JSON when none matches
type ShipmentEndpoint =
    [<WolverineGet("/fsharp/conneg/shipment")>]
    static member Get() : Shipment = { Id = 7; Carrier = "UPS" }

    [<Writes("text/plain")>]
    static member WriteText(context: HttpContext, shipment: Shipment) : Task =
        context.Response.WriteAsync($"{shipment.Carrier} #{shipment.Id}")

    [<Writes("text/csv")>]
    static member WriteCsv(context: HttpContext, shipment: Shipment) : ValueTask =
        ValueTask(context.Response.WriteAsync($"Id,Carrier\n{shipment.Id},{shipment.Carrier}"))
// end-snippet

/// Strict: 406 when nothing matches
[<StrictConneg>]
type StrictShipmentEndpoint =
    [<WolverineGet("/fsharp/conneg/shipment/strict")>]
    static member Get() : Shipment = { Id = 8; Carrier = "DHL" }

    [<Writes("text/plain")>]
    static member WriteText(context: HttpContext, shipment: Shipment) : Task =
        context.Response.WriteAsync($"{shipment.Carrier} #{shipment.Id}")

/// RFC 9110 negotiation, JSON offered first
[<NegotiateMediaTypes>]
type NegotiatedShipmentEndpoint =
    [<WolverineGet("/fsharp/negotiated/shipment")>]
    static member Get() : Shipment = { Id = 9; Carrier = "FedEx" }

    [<Writes("text/plain")>]
    static member WriteText(context: HttpContext, shipment: Shipment) : Task =
        context.Response.WriteAsync($"{shipment.Carrier} #{shipment.Id}")

/// RFC 9110 negotiation, 406 when nothing matches
[<NegotiateMediaTypes>]
[<StrictConneg>]
type StrictNegotiatedShipmentEndpoint =
    [<WolverineGet("/fsharp/negotiated/shipment/strict")>]
    static member Get() : Shipment = { Id = 10; Carrier = "USPS" }

    [<Writes("text/csv")>]
    static member WriteCsv(context: HttpContext, shipment: Shipment) : Task =
        context.Response.WriteAsync($"Id,Carrier\n{shipment.Id},{shipment.Carrier}")

/// A scoped service the app sources from HttpContext.RequestServices (SourceServiceFromHttpContext)
type IRequestGreeting =
    abstract Greet: name: string -> string

type RequestGreeting() =
    interface IRequestGreeting with
        member _.Greet(name) = $"Hello, {name}"

type RequestServicesEndpoint =
    [<WolverineGet("/fsharp/request-services/{name}")>]
    static member Get(name: string, greeting: IRequestGreeting) = greeting.Greet name

/// Adds Wolverine's WriteContentType and WriteContentLength frames to the endpoint it decorates
type ContentHeadersAttribute(contentType: string) =
    inherit ModifyHttpChainAttribute()

    override this.Modify(chain: HttpChain, rules: GenerationRules) =
        chain.Middleware.Add(WriteContentType(contentType))

        // The length of the {text} route value, a string
        match chain.FindRouteVariable(typeof<string>, "text") with
        | true, text -> chain.Middleware.Add(WriteContentLength(text))
        | _ -> ()

type ContentHeadersEndpoint =
    [<WolverineGet("/fsharp/content-headers/{text}")>]
    [<ContentHeaders("text/x-fsharp")>]
    static member Get(text: string, context: HttpContext) : Task = context.Response.WriteAsync(text)
