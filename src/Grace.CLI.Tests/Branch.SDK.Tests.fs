namespace Grace.CLI.Tests

open Grace.SDK
open Grace.Shared
open Grace.Shared.Parameters.Branch
open Grace.Types.Branch
open Grace.Types.Common
open NUnit.Framework
open System
open System.IO
open System.Net.Http
open System.Runtime.Loader
open System.Text
open System.Text.Json
open System.Threading.Tasks

/// Supply one HTTP response in memory. ConnectCallback captures the request before HttpClient writes it.
type private BranchReply(bytes: byte array) =
    inherit MemoryStream(bytes)
    override _.Write(_, _, _) = ()
    override _.WriteAsync(_, _) = ValueTask.CompletedTask

/// Each run uses a fresh SDK so configuring its shared HTTP handler cannot affect other tests.
type BranchSdkInvocation =
    /// Send public requests through the SDK and compare their JSON with the current Branch parameter contract.
    static member Run() : Task =
        task {
            let branchId = Guid.Parse "22222222-2222-4222-8222-222222222222"
            let repositoryId = Guid.Parse "33333333-3333-4333-8333-333333333333"
            use handler = Utilities.socketsHttpHandler
            handler.UseProxy <- false
            let mutable reply = ""
            let requests = ResizeArray<string * string * string * JsonElement>()

            /// Capture the SDK's own JsonContent. Never open a socket, even on an unexpected request.
            let connect (context: SocketsHttpConnectionContext) cancellation =
                task {
                    let request = context.InitialRequestMessage
                    let! body = request.Content.ReadAsStringAsync(cancellation)
                    let header name = request.Headers.GetValues(name) |> Seq.exactlyOne

                    requests.Add(
                        request.Method.Method + " " + request.RequestUri.AbsolutePath,
                        header "X-Api-Version",
                        header "X-Correlation-Id",
                        JsonElement.Parse body
                    )

                    let size = Encoding.UTF8.GetByteCount reply
                    let response = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {size}\r\nConnection: close\r\n\r\n{reply}"
                    return new BranchReply(Encoding.UTF8.GetBytes response) :> Stream
                }
                |> ValueTask<Stream>

            handler.ConnectCallback <- Func<_, _, _>(connect)

            /// Require one POST with the caller's correlation in both the header and body.
            let check route (correlation: string) =
                let path, date, header, body = Seq.exactlyOne requests
                requests.Clear()
                Assert.That(path, Is.EqualTo("POST /branch/" + route))
                Assert.That(date, Is.EqualTo("2023-10-01"))
                Assert.That(header, Is.EqualTo correlation)
                Assert.That(body.GetProperty("CorrelationId").GetString(), Is.EqualTo correlation)
                Assert.That(body.GetProperty("RepositoryId").GetGuid(), Is.EqualTo repositoryId)
                body

            let dto = { BranchDto.Default with BranchId = branchId; BranchName = "demo"; RepositoryId = repositoryId; SaveEnabled = true }

            for id, name, tag in [ string branchId, "", "by-id"; "", "demo", "by-name" ] do
                reply <- Utilities.serialize (GraceReturnValue.Create dto tag)
                let! result = Branch.Get(GetBranchParameters(BranchId = id, BranchName = name, RepositoryId = string repositoryId, CorrelationId = tag))
                let body = check "Get" tag
                Assert.That(body.GetProperty("BranchId").GetString(), Is.EqualTo id)
                Assert.That(body.GetProperty("BranchName").GetString(), Is.EqualTo name)

                match result with
                | Error error -> Assert.Fail error.Error
                | Ok response ->
                    Assert.That(response.CorrelationId, Is.EqualTo tag)
                    Assert.That(response.ReturnValue.BranchId, Is.EqualTo branchId)
                    Assert.That(response.ReturnValue.BranchName, Is.EqualTo "demo")
                    Assert.That(response.ReturnValue.SaveEnabled, Is.True)

            for enabled, tag in [ true, "on"; false, "off" ] do
                reply <- Utilities.serialize (GraceReturnValue.Create ("accepted-" + tag) tag)

                let! result =
                    Branch.EnableSave(
                        EnableFeatureParameters(BranchId = string branchId, RepositoryId = string repositoryId, CorrelationId = tag, Enabled = enabled)
                    )

                let body = check "EnableSave" tag
                Assert.That(body.GetProperty("BranchId").GetGuid(), Is.EqualTo branchId)
                // The current serializer omits false. The receiver must still bind the requested setting.
                if enabled then
                    Assert.That(body.GetProperty("Enabled").GetBoolean(), Is.True)
                else
                    Assert.That(fst (body.TryGetProperty "Enabled"), Is.False)

                let decoded = JsonSerializer.Deserialize<EnableFeatureParameters>(body, Constants.JsonSerializerOptions)
                Assert.That(decoded.Enabled, Is.EqualTo enabled)

                match result with
                | Error error -> Assert.Fail error.Error
                | Ok response ->
                    Assert.That(response.CorrelationId, Is.EqualTo tag)
                    Assert.That(response.ReturnValue, Is.EqualTo("accepted-" + tag))
        }

/// Keep the temporary server address and the SDK's process-wide HTTP settings out of other tests.
[<NonParallelizable>]
type BranchSdkTests() =
    /// Load private copies because a SocketsHttpHandler cannot be reconfigured after its first request.
    [<Test>]
    member _.GetAndEnableSaveUseTheReleasedBranchContract() =
        task {
            let context = new AssemblyLoadContext("Branch SDK requests", isCollectible = true)
            let key = Constants.EnvironmentVariables.GraceServerUri
            let previous = Environment.GetEnvironmentVariable key

            try
                Environment.SetEnvironmentVariable(key, "http://127.0.0.1:32123")

                for assembly in
                    [
                        typeof<BranchDto>.Assembly
                        typeof<GetBranchParameters>.Assembly
                        typeof<Branch>.Assembly
                    ] do
                    context.LoadFromAssemblyPath assembly.Location |> ignore

                let invocation = typeof<BranchSdkInvocation>
                let tests = context.LoadFromAssemblyPath invocation.Assembly.Location
                let run = tests.GetType(invocation.FullName, true).GetMethod(nameof BranchSdkInvocation.Run)
                do! run.Invoke(null, [||]) :?> Task
            finally
                Environment.SetEnvironmentVariable(key, previous)
                context.Unload()
        }
