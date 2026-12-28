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
    type WebhookRulesState = { Rules: WebhookRule list }

    /// Update and SetStatus return no rule and no write for missing or deleted IDs.
    let internal applyCommand (rules: WebhookRule list) command =
        /// Replaces the saved rule in place, so every other rule keeps its position and value.
        let change webhookRuleId update =
            match rules
                  |> List.tryFind (fun rule -> rule.WebhookRuleId = webhookRuleId)
                with
            | None -> None, None
            | Some saved when saved.Status = WebhookRuleStatus.Deleted -> None, None
            | Some saved ->
                let updated: WebhookRule = update saved

                Some updated,
                rules
                |> List.map (fun rule -> if rule.WebhookRuleId = webhookRuleId then updated else rule)
                |> Some

        match command with
        | WebhookRuleCommand.Create rule ->
            match rules
                  |> List.tryFind (fun saved -> saved.WebhookRuleId = rule.WebhookRuleId)
                with
            | Some saved -> Some saved, None
            | None -> Some rule, Some(rules @ [ rule ])
        | WebhookRuleCommand.Update rule ->
            // Keep any Enable or Disable saved since the caller read the rule.
            change rule.WebhookRuleId (fun saved ->
                { rule with Status = saved.Status; Scope = saved.Scope; CreatedBy = saved.CreatedBy; CreatedAt = saved.CreatedAt })
        | WebhookRuleCommand.SetStatus (webhookRuleId, status, updatedAt) ->
            change webhookRuleId (fun saved -> { saved with Status = status; UpdatedAt = Some updatedAt })

    /// Implements the Orleans grain that holds one Repository's webhook rules. Its key is the RepositoryId.
    type WebhookRulesActor([<PersistentState(StateName.WebhookRules, Grace.Shared.Constants.GraceActorStorage)>] state: IPersistentState<WebhookRulesState>) =
        inherit Grain()

        let mutable rules: WebhookRule list = []

        /// Requests deactivation without exposing the inherited protected call to a task state machine.
        member private this.DeactivateActorOnIdle() = this.DeactivateOnIdle()

        /// Loads the saved rules. Orleans fails the activation, and so every call to it, when this raises or when the
        /// storage read before it does. Only a Repository with no document has no rules.
        override _.OnActivateAsync _ =
            if state.RecordExists then
                if isNull (box state.State) then
                    raise (InvalidOperationException "The saved webhook rules document has no rules in it.")

                rules <- state.State.Rules

            Task.CompletedTask

        interface IWebhookRulesActor with
            /// Returns every saved rule.
            member _.GetAll _ = Task.FromResult(List.toArray rules)

            /// Saves one change before any later call can see it.
            member this.Handle command _ =
                task {
                    match command with
                    | WebhookRuleCommand.Create rule when rule.Scope.RepositoryId <> this.GetPrimaryKey() ->
                        raise (ArgumentException "The webhook rule belongs to another Repository.")
                    | _ -> ()

                    let result, changedRules = applyCommand rules command

                    match changedRules with
                    | None -> ()
                    | Some changedRules ->
                        state.State <- { Rules = changedRules }
                        do! writeStateOrRetireActivation state (fun () -> this.DeactivateActorOnIdle())
                        rules <- changedRules

                    return result
                }
