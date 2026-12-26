namespace Grace.Server.Tests

open Giraffe
open Grace.Server
open Grace.Shared
open Grace.Shared.Parameters.DirectoryVersion
open Grace.Shared.Validation.Errors
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open NUnit.Framework
open OpenTelemetry
open OpenTelemetry.Resources
open OpenTelemetry.Trace
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Text
open System.Threading.Tasks

/// Keeps finished activities in memory. The tests register no exporter, so nothing leaves the process.
type CapturedActivities() =
    inherit BaseProcessor<Activity>()

    /// Every activity that has finished.
    member val Finished = ConcurrentQueue<Activity>()

    /// Keeps one finished activity.
    override this.OnEnd activity = this.Finished.Enqueue activity

/// Covers the names an operator uses to find Grace Server's traces and the handler steps inside them.
[<Parallelizable(ParallelScope.All)>]
type TraceIdentityTests() =

    /// Runs a DirectoryVersion handler for a request that fails validation, so it needs no storage or Orleans.
    let runHandler handlerName =
        task {
            let parameters = GetParameters(RepositoryId = $"{Guid.NewGuid()}", DirectoryVersionId = $"{Guid.NewGuid()}", CorrelationId = "trace-identity")

            let context = DefaultHttpContext()
            context.Items[ Constants.CorrelationId ] <- parameters.CorrelationId
            context.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes(Utilities.serialize parameters))
            context.Response.Body <- new MemoryStream()

            context.RequestServices <-
                ServiceCollection()
                    .AddGiraffe()
                    .AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions))
                    .BuildServiceProvider()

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
            Sdk
                .CreateTracerProviderBuilder()
                .ConfigureResource(fun builder ->
                    Application.describeTelemetryResource attributes builder
                    |> ignore)
                .Build()

        let resource =
            provider.GetResource().Attributes
            |> Seq.map (fun attribute -> attribute.Key, string attribute.Value)
            |> Map.ofSeq

        Assert.That(resource["service.name"], Is.EqualTo "grace-server")
        Assert.That(resource["host.name"], Is.EqualTo "synthetic-host")

    /// A step recorded by a DirectoryVersion handler is labelled `DirectoryVersion`, not `Branch`.
    [<TestCase("processCommand")>]
    [<TestCase("processQuery")>]
    member _.DirectoryVersionStepsAreLabelledDirectoryVersion(handlerName: string) =
        task {
            let requestSourceName = $"synthetic-request-{Guid.NewGuid():N}"
            use requestSource = new ActivitySource(requestSourceName)
            use captured = new CapturedActivities()

            use _provider =
                Sdk
                    .CreateTracerProviderBuilder()
                    .AddSource(requestSourceName, "Branch", "DirectoryVersion")
                    .AddProcessor(captured)
                    .Build()

            use request = requestSource.StartActivity("request", ActivityKind.Server)
            do! runHandler handlerName

            // Other tests can record Branch steps at the same time, so this keeps only the steps inside this request.
            let steps =
                captured.Finished
                |> Seq.filter (fun activity -> activity.ParentSpanId = request.SpanId)
                |> Seq.map (fun activity -> $"{activity.Source.Name}: {activity.OperationName}")
                |> Seq.toArray

            Assert.That(steps, Is.EqualTo [| $"DirectoryVersion: {handlerName}" |])
        }
