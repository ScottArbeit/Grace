namespace Grace.CLI.Command

open Grace.Shared.Client.Configuration
open Grace.Types.Automation
open System

/// Holds the guide that `grace agent bootstrap` prints. The names come from the local configuration, so it needs no server.
/// Each command is on its own line and starts with "grace". A CLI test parses those lines, so keep commands out of the prose.
module AgentGuide =

    /// The JSON result of `grace agent bootstrap`. It adds the guide to the fields of AgentSessionOperationResult.
    type BootstrapResult = { Guide: string; Session: AgentSessionInfo; Message: string; OperationId: string; WasIdempotentReplay: bool }

    /// Shows a name, or the ID when the configuration has no name.
    let private nameOrId (name: string) (id: Guid) =
        if not <| String.IsNullOrWhiteSpace(name) then name
        elif id <> Guid.Empty then $"{id}"
        else "(not set)"

    /// Builds the guide for a directory that is connected to a Repository.
    let private connectedGuide (configuration: GraceConfiguration) =
        [
            "Grace guide for agents"
            ""
            "Grace is the version control system for this directory. Its configuration names:"
            $"  Owner:        {nameOrId configuration.OwnerName configuration.OwnerId}"
            $"  Organization: {nameOrId configuration.OrganizationName configuration.OrganizationId}"
            $"  Repository:   {nameOrId configuration.RepositoryName configuration.RepositoryId}"
            $"  Branch:       {nameOrId configuration.BranchName configuration.BranchId}"
            ""
            "Check status before you start, and again before you commit or promote."
            "  grace status"
            ""
            "Compare your files with the latest Save, the latest Commit, or the Promotion this Branch is based on."
            "  grace diff save"
            "  grace diff commit"
            "  grace diff promotion"
            ""
            "Save work in progress, for example before a risky change."
            "  grace save --message \"What you were doing\""
            ""
            "Commit when a piece of work is complete. The message is required."
            "  grace commit --message \"What changed and why\""
            ""
            "Rebase to bring in the parent Branch's latest Promotion. This changes files here, so save or commit first."
            "If Grace reports a potential promotion conflict, the rebase failed, but some files may already have changed."
            "  grace rebase"
            ""
            "Promote to the parent Branch only when asked."
            "Grace promotes your Branch's latest Commit or latest Promotion, whichever Reference is newer."
            "Your Branch must be based on the parent Branch's latest Promotion. If it isn't, rebase and commit first."
            "  grace promote --message \"What this delivers\""
            ""
            "Link your work to its WorkItem. Use the WorkItem's ID or number, and the ReferenceId of your Commit."
            "The second command lists recent References with their ReferenceIds."
            "  grace workitem show <WorkItem>"
            "  grace --output Json refs"
            "  grace workitem link ref <WorkItem> <ReferenceId>"
            "  grace workitem links list <WorkItem>"
            ""
            "Add --help to any command to see its options."
        ]

    /// Builds the guide for a directory that isn't connected to a Repository.
    let private notConnectedGuide =
        [
            "Grace guide for agents"
            ""
            "This directory isn't connected to a Grace Repository."
            ""
            "Set GRACE_SERVER_URI to the address of Grace Server and GRACE_TOKEN to your access token. Then check them."
            "  grace authenticate whoami"
            ""
            "Connect this directory. Grace saves its configuration in .grace and downloads the Repository's files here."
            "If you don't know which Repository to use, ask."
            "  grace connect <Owner>/<Organization>/<Repository>"
            ""
            "Then read the guide for that Repository."
            "  grace agent bootstrap"
        ]

    /// Builds the guide. A configuration that names no Repository, such as a new default one, counts as not connected.
    let build (configuration: GraceConfiguration option) =
        let namesRepository (configuration: GraceConfiguration) =
            configuration.RepositoryId <> Guid.Empty
            || not
               <| String.IsNullOrWhiteSpace(configuration.RepositoryName)

        let lines =
            match configuration with
            | Some configuration when namesRepository configuration -> connectedGuide configuration
            | _ -> notConnectedGuide

        String.Join(Environment.NewLine, lines)
