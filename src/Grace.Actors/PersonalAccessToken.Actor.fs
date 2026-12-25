namespace Grace.Actors

open Grace.Actors.Constants
open Grace.Actors.Interfaces
open Grace.Shared
open Grace.Shared.Constants
open Grace.Shared.Utilities
open Grace.Types.PersonalAccessToken
open Grace.Types.Common
open Microsoft.Extensions.Logging
open NodaTime
open Orleans
open Orleans.Runtime
open Orleans.Storage
open System
open System.Security.Cryptography
open System.Threading.Tasks

/// Groups Orleans actor helpers for personal access token keys, proxies, state, or workflow transitions.
module PersonalAccessToken =

    /// Wraps personal access token record records exchanged by actor queries or projections.
    [<GenerateSerializer>]
    type PersonalAccessTokenRecord =
        {
            TokenId: PersonalAccessTokenId
            Name: string
            CreatedAt: Instant
            ExpiresAt: Instant option
            LastUsedAt: Instant option
            RevokedAt: Instant option
            Salt: byte array
            Hash: byte array
            Claims: string list
            GroupIds: string list
        }

    /// Stores durable state for personal access token state.
    [<GenerateSerializer>]
    type PersonalAccessTokenState = { Tokens: PersonalAccessTokenRecord list }

    /// Groups Orleans actor helpers for personal access token state keys, proxies, state, or workflow transitions.
    module PersonalAccessTokenState =
        let Empty = { Tokens = [] }

    /// Implements the Orleans grain for personal access token actor.
    type PersonalAccessTokenActor
        (
            [<PersistentState(StateName.PersonalAccessToken, Grace.Shared.Constants.GraceActorStorage)>] state: IPersistentState<PersonalAccessTokenState>,
            loggerFactory: ILoggerFactory
        ) =
        inherit Grain()

        let log = loggerFactory.CreateLogger("PersonalAccessToken.Actor")

        let mutable tokenState = PersonalAccessTokenState.Empty

        override this.OnActivateAsync(ct) =
            tokenState <- if state.RecordExists then state.State else PersonalAccessTokenState.Empty
            Task.CompletedTask

        /// Persists a proposed PAT state before making it visible to later actor calls.
        member private this.SaveState(proposedState: PersonalAccessTokenState) =
            task {
                state.State <- proposedState

                try
                    if proposedState.Tokens |> List.isEmpty then
                        do! state.ClearStateAsync()
                    else
                        do! state.WriteStateAsync()

                    tokenState <- proposedState
                with
                | ex ->
                    state.State <- tokenState
                    return raise ex
            }

        /// Builds the personal-access-token result returned after token state changes.
        member private _.Summarize(record: PersonalAccessTokenRecord) =
            {
                TokenId = record.TokenId
                Name = record.Name
                CreatedAt = record.CreatedAt
                ExpiresAt = record.ExpiresAt
                LastUsedAt = record.LastUsedAt
                RevokedAt = record.RevokedAt
            }

        /// Builds the personal-access-token result returned after token state changes.
        member private _.ComputeHash (salt: byte array) (secret: byte array) =
            let combined = Array.zeroCreate<byte> (salt.Length + secret.Length)
            Array.Copy(salt, 0, combined, 0, salt.Length)
            Array.Copy(secret, 0, combined, salt.Length, secret.Length)
            SHA256.HashData combined

        /// Builds token data needed by the PersonalAccessToken actor.
        member private this.CreateToken
            (name: string)
            (claims: string list)
            (groupIds: string list)
            (expiresAt: Instant option)
            (now: Instant)
            (correlationId: CorrelationId)
            =
            task {
                let existingName =
                    tokenState.Tokens
                    |> List.exists (fun token -> token.Name.Equals(name, StringComparison.OrdinalIgnoreCase))

                if existingName then
                    return Error(GraceError.Create "Token name already exists." correlationId)
                else
                    let tokenId = Guid.NewGuid()
                    let secret = Array.zeroCreate<byte> 32
                    let salt = Array.zeroCreate<byte> 32
                    RandomNumberGenerator.Fill(secret)
                    RandomNumberGenerator.Fill(salt)

                    let hash = this.ComputeHash salt secret

                    let record =
                        {
                            TokenId = tokenId
                            Name = name
                            CreatedAt = now
                            ExpiresAt = expiresAt
                            LastUsedAt = None
                            RevokedAt = None
                            Salt = salt
                            Hash = hash
                            Claims = claims
                            GroupIds = groupIds
                        }

                    let proposedState = { tokenState with Tokens = record :: tokenState.Tokens }

                    let! persistenceResult =
                        task {
                            try
                                do! this.SaveState proposedState
                                return Ok()
                            with
                            | :? InconsistentStateException ->
                                do! state.ReadStateAsync()
                                tokenState <- if state.RecordExists then state.State else PersonalAccessTokenState.Empty

                                let persistedDuplicate =
                                    tokenState.Tokens
                                    |> List.exists (fun token -> token.Name.Equals(name, StringComparison.OrdinalIgnoreCase))

                                if persistedDuplicate then
                                    return Error(GraceError.Create "Token name already exists." correlationId)
                                else
                                    let refreshedProposal = { tokenState with Tokens = record :: tokenState.Tokens }
                                    do! this.SaveState refreshedProposal
                                    return Ok()
                        }

                    match persistenceResult with
                    | Error error -> return Error error
                    | Ok () ->
                        let userId = this.GetPrimaryKeyString()
                        let token = formatToken userId tokenId secret
                        let summary = this.Summarize record
                        let result = { Token = token; Summary = summary }

                        log.LogInformation(
                            "{CurrentInstant}: Created PAT for user {UserId}. CorrelationId: {CorrelationId}; TokenId: {TokenId}.",
                            getCurrentInstantExtended (),
                            userId,
                            correlationId,
                            tokenId
                        )

                        return Ok result
            }

        /// Returns list tokens data from the PersonalAccessToken actor state or related storage.
        member private this.ListTokens (includeRevoked: bool) (includeExpired: bool) (now: Instant) (_correlationId: CorrelationId) =
            task {
                /// Checks whether the token expiration timestamp is in the past.
                let isExpired (token: PersonalAccessTokenRecord) =
                    match token.ExpiresAt with
                    | None -> false
                    | Some expiresAt -> expiresAt <= now

                let filtered =
                    tokenState.Tokens
                    |> List.filter (fun token ->
                        let revokedOk = includeRevoked || token.RevokedAt.IsNone
                        let expiredOk = includeExpired || not (isExpired token)
                        revokedOk && expiredOk)
                    |> List.sortByDescending (fun token -> token.CreatedAt)
                    |> List.map this.Summarize

                return filtered
            }

        /// Removes or invalidates revoke token data from the PersonalAccessToken actor state.
        member private this.RevokeToken (tokenId: PersonalAccessTokenId) (now: Instant) (correlationId: CorrelationId) =
            task {
                match tokenState.Tokens
                      |> List.tryFind (fun token -> token.TokenId = tokenId)
                    with
                | None -> return Error(GraceError.Create "Token not found." correlationId)
                | Some record ->
                    let updated = { record with RevokedAt = Some now }

                    let remaining =
                        tokenState.Tokens
                        |> List.filter (fun token -> token.TokenId <> tokenId)

                    let proposedState = { tokenState with Tokens = updated :: remaining }
                    do! this.SaveState proposedState
                    return Ok(this.Summarize updated)
            }

        /// Accepts the token only if it is known, unrevoked, unexpired and its secret matches. Every call checks all four; only saving LastUsedAt is skipped.
        member private this.ValidateToken (tokenId: PersonalAccessTokenId) (secret: byte array) (now: Instant) (_correlationId: CorrelationId) =
            task {
                /// Checks whether the token expiration timestamp is in the past.
                let isExpired (token: PersonalAccessTokenRecord) =
                    match token.ExpiresAt with
                    | None -> false
                    | Some expiresAt -> expiresAt <= now

                /// True when the saved LastUsedAt is missing or a minute or more from now. A saved time ahead of now means the clock moved back.
                let lastUsedNeedsSave (token: PersonalAccessTokenRecord) =
                    match token.LastUsedAt with
                    | None -> true
                    | Some lastUsedAt ->
                        let age = now - lastUsedAt
                        let oneMinute = Duration.FromMinutes 1L
                        age >= oneMinute || age <= -oneMinute

                match tokenState.Tokens
                      |> List.tryFind (fun token -> token.TokenId = tokenId)
                    with
                | None -> return None
                | Some record ->
                    if record.RevokedAt.IsSome || isExpired record then
                        return None
                    else
                        let computed = this.ComputeHash record.Salt secret

                        if CryptographicOperations.FixedTimeEquals(computed, record.Hash) then
                            if lastUsedNeedsSave record then
                                let updated = { record with LastUsedAt = Some now }

                                let remaining =
                                    tokenState.Tokens
                                    |> List.filter (fun token -> token.TokenId <> tokenId)

                                let proposedState = { tokenState with Tokens = updated :: remaining }
                                do! this.SaveState proposedState

                            let result = { TokenId = record.TokenId; UserId = this.GetPrimaryKeyString(); Claims = record.Claims; GroupIds = record.GroupIds }

                            return Some result
                        else
                            return None
            }

        interface IPersonalAccessTokenActor with
            /// Builds token data needed by the PersonalAccessToken actor.
            member this.CreateToken name claims groupIds expiresAt now correlationId = this.CreateToken name claims groupIds expiresAt now correlationId

            /// Returns list tokens data from the PersonalAccessToken actor state or related storage.
            member this.ListTokens includeRevoked includeExpired now correlationId = this.ListTokens includeRevoked includeExpired now correlationId

            /// Removes or invalidates revoke token data from the PersonalAccessToken actor state.
            member this.RevokeToken tokenId now correlationId = this.RevokeToken tokenId now correlationId

            /// Validates token before the operation continues.
            member this.ValidateToken tokenId secret now correlationId = this.ValidateToken tokenId secret now correlationId
