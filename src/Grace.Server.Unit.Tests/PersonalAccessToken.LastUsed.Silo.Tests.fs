namespace Grace.Server.Tests

open Grace.Actors
open Grace.Actors.Interfaces
open Grace.Types.PersonalAccessToken
open NodaTime
open NUnit.Framework
open Orleans
open Orleans.Core.Internal
open Orleans.Runtime
open System

/// Uses personal access tokens against the real actor, hosted by an in-process Orleans silo.
[<NonParallelizable>]
type PersonalAccessTokenLastUsedSiloTests() =

    /// A token's saved last-used time is never a minute or more from its latest accepted use, uses inside that minute save
    /// nothing, and every use is still checked for a wrong secret, expiry and revocation.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.LastUsedTimeIsSavedOncePerMinutePerTokenAndEveryUseIsChecked() =
        task {
            use! silo = InProcessSilo.Start(TimeSpan.FromSeconds 30.0)

            let userId = $"last-used-{Guid.NewGuid():N}"
            let user = silo.GrainFactory.GetGrain<IPersonalAccessTokenActor>(userId)
            let userGrainId = GrainExtensions.GetGrainId user
            let start = Instant.FromUtc(2026, 12, 24, 12, 0)
            let after (seconds: int64) = start.Plus(Duration.FromSeconds seconds)
            silo.Storage.Seed(userGrainId, PersonalAccessToken.PersonalAccessTokenState.Empty)

            let mutable saves = 0
            let mutable activations = 0
            let mutable refuseSaves = false

            silo.Storage.BeforeRead <- fun grainId -> if grainId = userGrainId then activations <- activations + 1

            silo.Storage.BeforeWrite <-
                fun grainId ->
                    if grainId = userGrainId then
                        if refuseSaves then failwith "Token save refused"
                        saves <- saves + 1

            /// Creates one token and returns its id and secret.
            let create name expiresAt =
                task {
                    match! user.CreateToken name [] [] expiresAt start "create" with
                    | Ok created ->
                        match tryParseToken created.Token with
                        | Some (_, tokenId, secret) -> return tokenId, secret
                        | None -> return failwith "The created token did not parse."
                    | Error error -> return failwith error.Error
                }

            /// Whether the actor accepts this token at this time.
            let accepts (tokenId, secret) now =
                task {
                    let! result = user.ValidateToken tokenId secret now "use"
                    return result.IsSome
                }

            /// The last-used time the token list shows. It must equal the saved one, so no reader sees a time that a restart takes back.
            let lastUsed (tokenId, _) =
                task {
                    let! listed = user.ListTokens true true start "list"

                    let shown =
                        (listed
                         |> List.find (fun token -> token.TokenId = tokenId))
                            .LastUsedAt

                    let stored =
                        silo.Storage.Stored<PersonalAccessToken.PersonalAccessTokenState>(userGrainId)
                        |> Option.get

                    let saved =
                        (stored.Tokens
                         |> List.find (fun token -> token.TokenId = tokenId))
                            .LastUsedAt

                    Assert.That((shown = saved), Is.True, $"Shown {shown}, saved {saved}.")
                    return shown
                }

            /// Asserts that one use is accepted, how many saves it makes, and the last-used time afterwards.
            let useToken token now (expectedSaves: int) (expectedLastUsed: Instant) (because: string) =
                task {
                    let before = saves
                    let! accepted = accepts token now
                    let! recorded = lastUsed token
                    Assert.That(accepted, Is.True, because)
                    Assert.That(recorded, Is.EqualTo(Some expectedLastUsed), because)
                    Assert.That(saves - before, Is.EqualTo expectedSaves, because)
                }

            let! laptop = create "laptop" None
            let! phone = create "phone" None
            let! brief = create "brief" (Some(after 30L))

            refuseSaves <- true

            let! refusal =
                task {
                    try
                        let! accepted = accepts laptop start
                        return $"accepted: {accepted}"
                    with
                    | ex -> return ex.Message
                }

            refuseSaves <- false
            Assert.That(refusal, Does.Contain "Token save refused")
            let! afterRefusal = lastUsed laptop
            Assert.That(afterRefusal, Is.EqualTo Option<Instant>.None, "A refused save must not look recorded.")

            do! useToken laptop start 1 start "The first use is saved."
            do! useToken laptop (after 59L) 0 start "A use inside the minute saves nothing."
            do! useToken phone (after 59L) 1 (after 59L) "The laptop's recent use must not hide the phone's first use."

            let activationsBefore = activations

            do!
                user
                    .AsReference<IGrainManagementExtension>()
                    .DeactivateOnIdle()

            do! useToken laptop (after 59L) 0 start "A new activation continues from the saved time."
            Assert.That(activations, Is.GreaterThan activationsBefore, "The actor should have been activated again.")
            do! useToken laptop (after 60L) 1 (after 60L) "A use one minute later is saved."
            do! useToken laptop (after 50L) 0 (after 60L) "A slightly older request does not move the time back."
            do! useToken laptop (after -3600L) 1 (after -3600L) "A clock corrected by an hour does not leave a future time."

            do! useToken brief (after 20L) 1 (after 20L) "The token has not expired."
            let! expiredAccepted = accepts brief (after 30L)
            Assert.That(expiredAccepted, Is.False, "Expiry applies inside the minute.")

            let! wrongSecretAccepted = accepts (fst phone, snd laptop) (after 59L)
            Assert.That(wrongSecretAccepted, Is.False, "The secret is checked inside the minute.")

            let savesBeforeRevoke = saves
            let! revoked = user.RevokeToken (fst phone) (after 60L) "revoke"
            Assert.That(Result.isOk revoked, Is.True)
            Assert.That(saves - savesBeforeRevoke, Is.EqualTo 1, "Revoking saves at once.")
            let! revokedAccepted = accepts phone (after 60L)
            Assert.That(revokedAccepted, Is.False, "Revocation applies inside the minute.")
        }
