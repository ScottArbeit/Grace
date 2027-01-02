namespace Grace.Actors

open Grace.Actors.Constants
open Grace.Actors.Interfaces
open Grace.Actors.Types
open Grace.Types.Webhooks
open Orleans
open Orleans.Runtime
open System
open System.Threading.Tasks

/// Saves each Repository's webhook rules in one document.
module WebhookRules =

    /// Every webhook rule of one Repository, including disabled and deleted rules.
    type WebhookRulesState = { Rules: WebhookRule list; EncryptedSecrets: (WebhookRuleId * string) list }

    /// Applies a command to the saved rules. Returns the rule as it should be saved, or None when there is no rule with
    /// that ID, and the rules to save, or None when nothing changes.
    let internal applyCommand (rules: WebhookRule list) command =
        /// Replaces the saved rule in place, so every other rule keeps its position and value.
        let change webhookRuleId update =
            match rules |> List.tryFind (fun rule -> rule.WebhookRuleId = webhookRuleId) with
            | None -> None, None
            | Some saved ->
                let updated: WebhookRule = update saved

                Some updated,
                rules
                |> List.map (fun rule -> if rule.WebhookRuleId = webhookRuleId then updated else rule)
                |> Some

        match command with
        | WebhookRuleCommand.Create(rule, _) ->
            match rules |> List.tryFind (fun saved -> saved.WebhookRuleId = rule.WebhookRuleId) with
            | Some saved -> Some saved, None
            | None -> Some rule, Some(rules @ [ rule ])
        | WebhookRuleCommand.RotateSecret(id, version, _, updatedAt) ->
            change id (fun saved -> { saved with SigningSecretVersion = version; UpdatedAt = Some updatedAt })
        | WebhookRuleCommand.Update rule ->
            // An ordinary edit can arrive after a status change or a secret rotation. Keep both saved values.
            change rule.WebhookRuleId (fun saved ->
                { rule with
                    SigningSecretVersion = saved.SigningSecretVersion
                    Status = saved.Status
                    Scope = saved.Scope
                    CreatedBy = saved.CreatedBy
                    CreatedAt = saved.CreatedAt
                })
        | WebhookRuleCommand.SetStatus(webhookRuleId, status, updatedAt) ->
            change webhookRuleId (fun saved -> { saved with Status = status; UpdatedAt = Some updatedAt })

    /// Implements the Orleans grain that holds one Repository's webhook rules. Its key is the RepositoryId.
    type WebhookRulesActor([<PersistentState(StateName.WebhookRules, Grace.Shared.Constants.GraceActorStorage)>] state: IPersistentState<WebhookRulesState>) =
        inherit Grain()

        let mutable rules: WebhookRule list = []
        let mutable encryptedSecrets: (WebhookRuleId * string) list = []

        /// Requests deactivation without exposing the inherited protected call to a task state machine.
        member private this.DeactivateActorOnIdle() = this.DeactivateOnIdle()

        /// Loads the saved rules. Orleans fails the activation, and so every call to it, when this raises or when the
        /// storage read before it does. Only a Repository with no document has no rules.
        override _.OnActivateAsync _ =
            if state.RecordExists then
                if isNull (box state.State) then
                    raise (InvalidOperationException "The saved webhook rules document has no rules in it.")

                rules <- state.State.Rules

                if not (isNull (box state.State.EncryptedSecrets)) then
                    encryptedSecrets <- state.State.EncryptedSecrets

            Task.CompletedTask

        interface IWebhookRulesActor with
            /// Returns every saved rule.
            member _.GetAll _ = Task.FromResult(List.toArray rules)

            /// A concurrent rotation makes a stale lookup fail so dispatch can retry with the new rule.
            member _.GetEncryptedSecret id version _ =
                let current =
                    rules
                    |> List.exists (fun rule -> rule.WebhookRuleId = id && rule.SigningSecretVersion = version)

                Task.FromResult(
                    if current then
                        encryptedSecrets
                        |> List.tryPick (fun (key, value) -> if key = id then Some value else None)
                    else
                        None
                )

            /// Saves one change before any later call can see it.
            member this.Handle command _ =
                task {
                    match command with
                    | WebhookRuleCommand.Create(rule, _) when rule.Scope.RepositoryId <> this.GetPrimaryKey() ->
                        raise (ArgumentException "The webhook rule belongs to another Repository.")
                    | _ -> ()

                    let result, changedRules = applyCommand rules command

                    match changedRules with
                    | None -> ()
                    | Some changedRules ->
                        let nextSecrets =
                            match command with
                            | WebhookRuleCommand.Create(rule, encrypted) -> (rule.WebhookRuleId, encrypted) :: encryptedSecrets
                            | WebhookRuleCommand.RotateSecret(id, _, encrypted, _) ->
                                (id, encrypted) :: (encryptedSecrets |> List.filter (fun (key, _) -> key <> id))
                            | _ -> encryptedSecrets

                        state.State <- { Rules = changedRules; EncryptedSecrets = nextSecrets }
                        do! writeStateOrRetireActivation state (fun () -> this.DeactivateActorOnIdle())
                        rules <- changedRules
                        encryptedSecrets <- nextSecrets

                    return result
                }
