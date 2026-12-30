namespace Grace.Server.Unit.Tests

open System
open System.Security.Cryptography
open System.Text
open Grace.Server
open Grace.Server.Security
open Grace.Shared
open Grace.Shared.Parameters.Cache
open Grace.Types.ArtifactGrant
open NUnit.Framework
open Giraffe
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open System.IO
open System.Text.Json

/// Exercises the stateless permit's expiry, tamper resistance, and exact Cache process-key binding.
[<TestFixture>]
type CachePermitTests() =

    /// Encodes unpadded base64url values for the public JWK and P1363 signature fixture.
    let encode (bytes: byte array) = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')

    /// Creates one public JWK from the generated private test key.
    let publicJwk (key: ECDsa) : P256PublicJwk =
        let parameters = key.ExportParameters(false)
        { Kty = "EC"; Crv = "P-256"; X = encode parameters.Q.X; Y = encode parameters.Q.Y }

    /// Creates the exact immutable artifact bound into each test permit.
    let artifact =
        DirectoryVersionZipCacheArtifact.Create(
            Guid.Parse("4cb5fa2c-a145-4c6b-98d7-ee2274230f3e"),
            Guid.Parse("70c90fec-e491-456a-a8e5-971db046ec17"),
            String.replicate 64 "a"
        )

    /// Only a storage failure changes the response after successful binding.
    [<TestCase(true, 500); TestCase(false, 403)>]
    member _.``redeem distinguishes repository reads from later failures``(failRead: bool, expectedStatus: int) =
        task {
            use key = ECDsa.Create(ECCurve.NamedCurves.nistP256)
            let permit = Cache.createPermitForTest "user-1" (publicJwk key) artifact (DateTimeOffset.UtcNow.AddMinutes(1.0))
            let request = RedeemDirectoryVersionZipFillParameters()
            request.Permit <- permit

            request.Signature <-
                key.SignData(Encoding.UTF8.GetBytes permit, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)
                |> encode

            let errors = ResizeArray<string>()

            let logger =
                { new ILogger with
                    member _.IsEnabled _ = true
                    member _.BeginScope<'TState>(_: 'TState) = null

                    member _.Log<'TState>(level, _, state: 'TState, ex, formatter) =
                        if level = LogLevel.Error then
                            errors.Add(formatter.Invoke(state, ex))
                }

            let provider =
                { new ILoggerProvider with
                    member _.CreateLogger _ = logger
                    member _.Dispose() = ()
                }

            let mutable evaluatorRequests = 0

            use services =
                ServiceCollection()
                    .AddSingleton<IGracePermissionEvaluator>(fun _ ->
                        evaluatorRequests <- evaluatorRequests + 1
                        raise (InvalidOperationException("private evaluator detail")))
                    .AddSingleton<ILoggerProvider>(provider)
                    .AddLogging()
                    .AddGiraffe()
                    .AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions))
                    .BuildServiceProvider()

            use activity = (new System.Diagnostics.Activity("redeem")).Start()
            use body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(request, Constants.JsonSerializerOptions))
            use response = new MemoryStream()
            let context = DefaultHttpContext()
            context.RequestServices <- services
            context.Items[Constants.CorrelationId] <- "cachetest"
            context.Request.ContentType <- "application/json"
            context.Request.Body <- body
            context.Response.Body <- response
            let mutable reads = 0

            let readRepository _ _ _ =
                reads <- reads + 1

                if failRead then
                    raise (IOException("private read detail"))

                System.Threading.Tasks.Task.FromResult(Ok Grace.Types.Repository.RepositoryDto.Default)

            let! _ = Cache.redeemWith readRepository earlyReturn context
            Assert.That(reads, Is.EqualTo(1))
            Assert.That(evaluatorRequests, Is.EqualTo(if failRead then 0 else 1))
            Assert.That(context.Response.StatusCode, Is.EqualTo(expectedStatus))
            let message = Encoding.UTF8.GetString(response.ToArray())
            Assert.That(message, Does.Not.Contain("private evaluator detail"))
            Assert.That(message, Does.Not.Contain("private read detail"))
            Assert.That(message, Does.Not.Contain(permit))

            if failRead then
                Assert.That(message, Does.Contain("Cache redemption failed."))
                Assert.That(errors.Count, Is.EqualTo(1))
                Assert.That(errors[0], Does.Contain("IOException"))
                Assert.That(errors[0], Does.Not.Contain("private read detail"))
                Assert.That(errors[0], Does.Not.Contain(permit))
            else
                Assert.That(message, Does.Contain("Permit validation failed."))
                Assert.That(errors, Is.Empty)
        }

    /// Confirms only the bound process key can redeem the unaltered permit before Server-clock expiry.
    [<Test>]
    member _.``permit accepts only the exact process key before expiry``() =
        use expectedKey = ECDsa.Create(ECCurve.NamedCurves.nistP256)
        use wrongKey = ECDsa.Create(ECCurve.NamedCurves.nistP256)
        let now = DateTimeOffset.UtcNow
        let permit = Cache.createPermitForTest "user-1" (publicJwk expectedKey) artifact (now.AddSeconds(60.0))

        let sign (key: ECDsa) (value: string) =
            key.SignData(Encoding.UTF8.GetBytes(value), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)
            |> encode

        Assert.Multiple(
            Action(fun () ->
                Assert.That(Cache.verifyPermitBindingForTest permit (sign expectedKey permit) now, Is.True)
                Assert.That(Cache.verifyPermitBindingForTest permit (sign wrongKey permit) now, Is.False)
                Assert.That(Cache.verifyPermitBindingForTest (permit + "x") (sign expectedKey permit) now, Is.False)
                Assert.That(Cache.verifyPermitBindingForTest permit (sign expectedKey permit) (now.AddSeconds(61.0)), Is.False))
        )

/// Exercises the one-process ES256 signing key without Server hosting or external storage.
[<TestFixture>]
type CacheArtifactGrantSignerTests() =

    /// Confirms one signer publishes only its public key and issues a valid fixed-lifetime grant.
    [<Test>]
    member _.``process signer issues a locally verifiable exact grant``() =
        use signer = CacheArtifactGrantSigner.Create()
        let now = DateTimeOffset.Parse("2026-08-26T12:00:00Z")

        let artifact =
            DirectoryVersionZipCacheArtifact.Create(
                Guid.Parse("4cb5fa2c-a145-4c6b-98d7-ee2274230f3e"),
                Guid.Parse("70c90fec-e491-456a-a8e5-971db046ec17"),
                String.replicate 64 "a"
            )

        let issued = signer.Issue(artifact, now)

        Assert.Multiple(
            Action(fun () ->
                Assert.That(signer.ValidationKey.KeyId, Is.Not.Empty)
                Assert.That(signer.ValidationKey.Algorithm, Is.EqualTo(CacheArtifactGrantContract.Algorithm))
                Assert.That(signer.ValidationKey.PublicJwk.Kty, Is.EqualTo("EC"))
                Assert.That(signer.ValidationKey.PublicJwk.Crv, Is.EqualTo("P-256"))
                Assert.That(signer.ValidationKey.PublicJwk.X, Is.Not.Empty)
                Assert.That(signer.ValidationKey.PublicJwk.Y, Is.Not.Empty)

                Assert.That(
                    ArtifactGrant.validate now signer.ValidationKey (CacheArtifactGrantValidationRequest.Create artifact) issued.Grant,
                    Is.EqualTo<Result<unit, CacheArtifactGrantValidationError>>(Ok())
                )

                Assert.That(issued.ExpiresAt, Is.EqualTo(now.AddMinutes(5.0))))
        )
