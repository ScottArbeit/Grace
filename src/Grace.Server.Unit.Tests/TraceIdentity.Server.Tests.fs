namespace Grace.Server.Tests

open Giraffe
open Grace.Server
open Grace.Shared
open Grace.Shared.Parameters.DirectoryVersion
open Grace.Shared.Validation.Errors
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Options
open NUnit.Framework
open OpenTelemetry
open OpenTelemetry.Exporter
open OpenTelemetry.Resources
open OpenTelemetry.Trace
open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Text
open System.Threading.Tasks

/// Exercises startup's trace registrations without starting a network exporter.
[<NonParallelizable>]
type TraceExporterTests() =

    /// Each configured destination registers its own exporter, even when both are present.
    [<TestCase(null, null, false, false)>]
    [<TestCase(" ", " ", false, false)>]
    [<TestCase("https://collector.invalid", null, true, false)>]
    [<TestCase(null, "InstrumentationKey=00000000-0000-0000-0000-000000000001", false, true)>]
    [<TestCase("https://collector.invalid", "InstrumentationKey=00000000-0000-0000-0000-000000000001", true, true)>]
    member _.RegistersConfiguredExporters(endpoint: string, connection: string, otlp: bool, azure: bool) =
        let services = ServiceCollection()

        services.AddOpenTelemetry().WithTracing(Action<_>(Application.configureTraceExporters endpoint connection))
        |> ignore

        // Inspect the SDK registrations before resolving a provider can start Azure Monitor.
        let registered optionsType = services |> Seq.exists (fun service -> service.ServiceType = optionsType)

        Assert.That(registered typeof<IOptionsFactory<OtlpExporterOptions>>, Is.EqualTo otlp)
        Assert.That(registered typeof<IConfigureOptions<Azure.Monitor.OpenTelemetry.Exporter.AzureMonitorExporterOptions>>, Is.EqualTo azure)

    /// The previous fallback wrote the span name synchronously when the activity stopped.
    [<Test>]
    member _.NoDestinationLeavesTracesOffTheConsole() =
        let name = $"synthetic-{Guid.NewGuid():N}"
        use source = new ActivitySource(name)
        use output = new StringWriter()
        let original = Console.Out

        try
            Console.SetOut output
            let builder = Sdk.CreateTracerProviderBuilder().AddSource(name)
            Application.configureTraceExporters null null builder
            use provider = builder.Build()
            use span = source.StartActivity(name)
            Assert.That(span, Is.Not.Null)
            span.Stop()
            Assert.That(provider.ForceFlush(), Is.True)
        finally
            Console.SetOut original

        Assert.That(output.ToString(), Does.Not.Contain name)

/// Covers the service name and request tags an operator uses to find Grace Server's traces. The tests register no
/// exporter, so nothing leaves the process.
[<Parallelizable(ParallelScope.All)>]
type TraceIdentityTests() =

    /// Runs a DirectoryVersion handler for a request that fails validation, so it needs no storage or Orleans.
    let runHandler handlerName =
        task {
            let parameters = GetParameters(RepositoryId = $"{Guid.NewGuid()}", DirectoryVersionId = $"{Guid.NewGuid()}", CorrelationId = "trace-identity")

            let context = DefaultHttpContext()
            context.Items[Constants.CorrelationId] <- parameters.CorrelationId
            context.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes(Utilities.serialize parameters))
            context.Response.Body <- new MemoryStream()

            context.RequestServices <-
                ServiceCollection().AddGiraffe().AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions)).BuildServiceProvider()

            let failValidation (_: GetParameters) =
                [|
                    ValueTask<Result<unit, DirectoryVersionError>>(Error DirectoryVersionError.InvalidDirectoryVersionId)
                |]

            let! _ =
                match handlerName with
                | "processCommand" ->
                    DirectoryVersion.processCommand context failValidation (fun _ _ ->
                        Task.FromException<_>(InvalidOperationException "Validation should have stopped the command."))
                | _ ->
                    DirectoryVersion.processQuery context parameters failValidation 1 (fun _ _ _ ->
                        Task.FromException<string>(InvalidOperationException "Validation should have stopped the query."))

            Assert.That(context.Response.StatusCode, Is.EqualTo StatusCodes.Status400BadRequest)
        }

    /// Traces carry the service name `grace-server`, which is also the name Aspire gives the resource.
    [<Test>]
    member _.TracesNameTheServiceGraceServer() =
        let attributes = Dictionary<string, obj>()
        attributes.Add("host.name", "synthetic-host")

        use provider =
            Sdk.CreateTracerProviderBuilder().ConfigureResource(fun builder -> Application.describeTelemetryResource attributes builder |> ignore).Build()

        let resource =
            provider.GetResource().Attributes
            |> Seq.map (fun attribute -> attribute.Key, string attribute.Value)
            |> Map.ofSeq

        Assert.That(resource["service.name"], Is.EqualTo "grace-server")
        Assert.That(resource["host.name"], Is.EqualTo "synthetic-host")

    /// A handler puts the correlation id and status code on the request's own trace. The provider also listens to the
    /// handler's name, so a step started inside the handler would take the tags and fail this test.
    [<TestCase("processCommand")>]
    [<TestCase("processQuery")>]
    member _.HandlersTagTheRequestTrace(handlerName: string) =
        task {
            let requestSourceName = $"synthetic-request-{Guid.NewGuid():N}"
            use requestSource = new ActivitySource(requestSourceName)

            use _provider = Sdk.CreateTracerProviderBuilder().AddSource(requestSourceName, "DirectoryVersion").Build()

            use request = requestSource.StartActivity("request", ActivityKind.Server)
            do! runHandler handlerName

            Assert.That(request.GetTagItem "correlation_id", Is.EqualTo "trace-identity")
            Assert.That(request.GetTagItem "http.status_code", Is.EqualTo StatusCodes.Status400BadRequest)
        }
