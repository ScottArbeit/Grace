namespace Grace.Actors

open Grace.Actors.Constants
open Grace.Actors.Interfaces
open Grace.Actors.Types
open Grace.Types.Webhooks
open Orleans
open Orleans.Runtime
open System
open System.Threading.Tasks

/// Saves each Repository's approval policies in one document.
module ApprovalPolicies =

    /// Every approval policy of one Repository, including disabled and deleted policies.
    type ApprovalPoliciesState = { Policies: ApprovalPolicy list }

    /// Applies a command to the saved policies. Returns the policy as it should be saved, or None when there is no policy with
    /// that ID, and the policies to save, or None when nothing changes.
    let internal applyCommand (policies: ApprovalPolicy list) command =
        /// Replaces the saved policy in place, so every other policy keeps its position and value.
        let change approvalPolicyId update =
            match
                policies
                |> List.tryFind (fun policy -> policy.ApprovalPolicyId = approvalPolicyId)
            with
            | None -> None, None
            | Some saved ->
                let updated: ApprovalPolicy = update saved

                Some updated,
                policies
                |> List.map (fun policy -> if policy.ApprovalPolicyId = approvalPolicyId then updated else policy)
                |> Some

        match command with
        | ApprovalPolicyCommand.Create policy ->
            match
                policies
                |> List.tryFind (fun saved -> saved.ApprovalPolicyId = policy.ApprovalPolicyId)
            with
            | Some saved -> Some saved, None
            | None -> Some policy, Some(policies @ [ policy ])
        | ApprovalPolicyCommand.Update policy ->
            // The caller built this from a policy it read earlier. Keeping the saved Status stops it undoing a Disable or
            // Delete that was saved in between.
            change policy.ApprovalPolicyId (fun saved ->
                let version = saved.Version + 1

                { policy with
                    Version = version
                    Status = saved.Status
                    Scope = { saved.Scope with ApprovalPolicyVersion = Some version }
                    CreatedBy = saved.CreatedBy
                    CreatedAt = saved.CreatedAt
                })
        | ApprovalPolicyCommand.SetStatus(approvalPolicyId, status, updatedAt) ->
            change approvalPolicyId (fun saved -> { saved with Status = status; UpdatedAt = Some updatedAt })

    /// Implements the Orleans grain that holds one Repository's approval policies. Its key is the RepositoryId.
    type ApprovalPoliciesActor
        ([<PersistentState(StateName.ApprovalPolicies, Grace.Shared.Constants.GraceActorStorage)>] state: IPersistentState<ApprovalPoliciesState>) =
        inherit Grain()

        let mutable policies: ApprovalPolicy list = []

        /// Requests deactivation without exposing the inherited protected call to a task state machine.
        member private this.DeactivateActorOnIdle() = this.DeactivateOnIdle()

        /// Loads the saved policies. Orleans fails the activation, and so every call to it, when this raises or when the
        /// storage read before it does. Only a Repository with no document has no policies.
        override this.OnActivateAsync _ =
            if state.RecordExists then
                if isNull (box state.State) then
                    raise (InvalidOperationException "The saved approval policies document has no policies in it.")

                let saved = state.State.Policies

                if
                    isNull (box saved)
                    || saved
                       |> List.exists (fun policy -> policy.Scope.RepositoryId <> this.GetPrimaryKey() || isNull (box policy.Status))
                then
                    raise (InvalidOperationException "Invalid saved approval policies.")

                policies <- saved

            Task.CompletedTask

        interface IApprovalPoliciesActor with
            /// Returns every saved policy.
            member _.GetAll _ = Task.FromResult(List.toArray policies)

            /// Saves one change before any later call can see it.
            member this.Handle command _ =
                task {
                    match command with
                    | ApprovalPolicyCommand.Create policy when policy.Scope.RepositoryId <> this.GetPrimaryKey() ->
                        raise (ArgumentException "The approval policy belongs to another Repository.")
                    | _ -> ()

                    let result, changedPolicies = applyCommand policies command

                    match changedPolicies with
                    | None -> ()
                    | Some changedPolicies ->
                        state.State <- { Policies = changedPolicies }
                        do! writeStateOrRetireActivation state (fun () -> this.DeactivateActorOnIdle())
                        policies <- changedPolicies

                    return result
                }
