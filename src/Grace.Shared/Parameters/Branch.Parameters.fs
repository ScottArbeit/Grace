namespace Grace.Shared.Parameters

open Grace.Shared.Parameters.Common
open Grace.Types.Annotation
open Grace.Types.Common
open System
open System.Text.Json.Serialization

/// Contains branch helpers.
module Branch =

    /// Parameters for many endpoints in the /branch path.
    type BranchParameters() =
        inherit CommonParameters()
        member val public OwnerId = String.Empty with get, set
        member val public OwnerName: OwnerName = String.Empty with get, set
        member val public OrganizationId = String.Empty with get, set
        member val public OrganizationName: OrganizationName = String.Empty with get, set
        member val public RepositoryId = String.Empty with get, set
        member val public RepositoryName: RepositoryName = String.Empty with get, set
        member val public BranchId = String.Empty with get, set
        member val public BranchName: BranchName = String.Empty with get, set

    /// Base class for parameters for branch queries.
    type BranchQueryParameters() =
        inherit BranchParameters()
        member val public Sha256Hash: Sha256Hash = String.Empty with get, set
        member val public ReferenceId = String.Empty with get, set

    /// Base class for branch query endpoints that support both SHA-256 and BLAKE3 locators.
    type BranchHashQueryParameters() =
        inherit BranchQueryParameters()
        member val public Blake3Hash: Blake3Hash = String.Empty with get, set

    /// Parameters for the /branch/create endpoint.
    type CreateBranchParameters() =
        inherit BranchParameters()
        member val public ParentBranchId = String.Empty with get, set
        member val public ParentBranchName: BranchName = String.Empty with get, set
        member val public ReferenceId: ReferenceId = ReferenceId.Empty with get, set
        member val public InitialPermissions: ReferenceType seq = [ Commit; Checkpoint; Save; Tag ] with get, set
        member val public Visibility = String.Empty with get, set
        member val public Ownership = String.Empty with get, set

    /// Parameters for the /branch/assign endpoint.
    type AssignParameters() =
        inherit BranchParameters()
        member val public ReferenceId: ReferenceId = ReferenceId.Empty with get, set
        member val public DirectoryVersionId: DirectoryVersionId = Guid.Empty with get, set
        member val public Sha256Hash: Sha256Hash = String.Empty with get, set
        member val public Blake3Hash: Blake3Hash = String.Empty with get, set
        member val public Message = String.Empty with get, set

    /// Parameters for the /branch/rebase endpoint.
    type RebaseParameters() =
        inherit BranchParameters()
        member val public ReferenceId: ReferenceId = ReferenceId.Empty with get, set
        member val public BasedOn: ReferenceId = ReferenceId.Empty with get, set

    /// Parameters for the various /branch/create[reference] endpoints.
    type CreateReferenceParameters() =
        inherit BranchParameters()
        member val public ReferenceId: ReferenceId = ReferenceId.Empty with get, set
        member val public DirectoryVersionId: DirectoryVersionId = Guid.Empty with get, set
        member val public Sha256Hash: Sha256Hash = String.Empty with get, set
        member val public Blake3Hash: Blake3Hash = String.Empty with get, set
        member val public Message = String.Empty with get, set

    /// Parameters for /branch/promote. BranchId names the receiving Branch. SourceBranchId names the child Branch whose
    /// work is promoted, and BasedOn names the receiving Branch's Promotion that work started from, as the caller
    /// observed it. The server verifies both before it records BasedOn on the new Promotion.
    type PromoteParameters() =
        inherit CreateReferenceParameters()
        member val public SourceBranchId: BranchId = BranchId.Empty with get, set
        member val public BasedOn: ReferenceId = ReferenceId.Empty with get, set

    /// Parameters for /branch/commit, including the stable Reference identity used for safe retries.
    type CommitReferenceParameters() =
        inherit CreateReferenceParameters()

    /// Parameters for the /branch/setName endpoint.
    type SetBranchNameParameters() =
        inherit BranchParameters()
        member val public NewName = String.Empty with get, set

    /// Parameters for the various /branch/enable[feature] endpoints.
    type EnableFeatureParameters() =
        inherit BranchParameters()
        member val public Enabled = false with get, set

    /// Parameters for the /branch/setPromotionMode endpoint.
    type SetPromotionModeParameters() =
        inherit BranchParameters()
        member val public PromotionMode = String.Empty with get, set

    /// Parameters for the /branch/delete endpoint.
    type DeleteBranchParameters() =
        inherit BranchParameters()
        member val public Force: bool = false with get, set
        member val public DeleteReason: DeleteReason = String.Empty with get, set
        member val public ReassignChildBranches: bool = false with get, set
        member val public NewParentBranchId: string = String.Empty with get, set
        member val public NewParentBranchName: string = String.Empty with get, set

    /// Parameters for the /branch/updateParentBranch endpoint.
    type UpdateParentBranchParameters() =
        inherit BranchParameters()
        member val public NewParentBranchId: string = String.Empty with get, set
        member val public NewParentBranchName: string = String.Empty with get, set

    /// Parameters for the /branch/getReference endpoint.
    type GetReferenceParameters() =
        inherit BranchQueryParameters()

    /// Parameters for the /branch/revealReference endpoint.
    type RevealReferenceParameters() =
        inherit BranchParameters()
        member val public ReferenceId: ReferenceId = ReferenceId.Empty with get, set
        member val public OperationId = String.Empty with get, set
        member val public Reason = String.Empty with get, set

    /// Selects the branch root whose server-ordered Reference boundary will accompany Connect materialization.
    type GetReferenceMaterializationBoundaryParameters() =
        inherit BranchQueryParameters()
        member val public DirectoryVersionId: DirectoryVersionId = DirectoryVersionId.Empty with get, set
        member val public ReferenceType = String.Empty with get, set

    /// Supplies the exact local root tuple whose missing Watch cursor must match history or baseline conservatively.
    type ResolveReferenceEventBoundaryParameters() =
        inherit BranchParameters()
        member val public DirectoryVersionId: DirectoryVersionId = DirectoryVersionId.Empty with get, set
        member val public Sha256Hash: Sha256Hash = String.Empty with get, set
        member val public Blake3Hash: Blake3Hash = String.Empty with get, set

    /// Requests eligible Reference events strictly after one branch-scoped opaque cursor.
    type ReplayReferenceEventsParameters() =
        inherit BranchParameters()
        member val public CursorRepositoryId = String.Empty with get, set
        member val public CursorBranchId = String.Empty with get, set
        member val public EventCursor = String.Empty with get, set

    /// Parameters for the /branch/getReferences and /branch/get[reference] endpoints.
    type GetReferencesParameters() =
        inherit BranchParameters()
        member val public FullSha = false with get, set
        member val public MaxCount = 50 with get, set

        /// GetTags matches the whole name ignoring case and returns the newest visible Tag with its stored spelling.
        [<JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)>]
        member val public TagName: string = null with get, set

    /// Represents get latest references by reference type parameters.
    type GetLatestReferencesByReferenceTypeParameters() =
        inherit BranchParameters()

        member val public ReferenceTypes: ReferenceType array = [| Promotion; Commit; Checkpoint; Save |] with get, set

    /// Parameters for the /branch/getDiffsForReferenceType endpoint.
    type GetDiffsForReferenceTypeParameters() =
        inherit BranchParameters()
        member val public ReferenceType = String.Empty with get, set
        member val public MaxCount = 50 with get, set

    /// Parameters for the /branch/getDiffsForReferences endpoint.
    type GetDiffsForReferencesParameters() =
        inherit BranchParameters()
        member val public References = String.Empty with get, set
        member val public MaxCount = 50 with get, set

    /// Parameters for the /branch/annotate endpoint.
    type AnnotateParameters() =
        inherit BranchParameters()
        member val public TargetReferenceId: ReferenceId = ReferenceId.Empty with get, set
        member val public Path: RelativePath = String.Empty with get, set
        member val public StartLine = 1 with get, set
        member val public EndLine = 1 with get, set
        member val public ReferenceTypes: ReferenceType array = Array.empty with get, set
        member val public MaxReferences = DefaultMaxReferences with get, set
        member val public IncludeLineText = false with get, set

        /// Combines StartLine and EndLine into the validated annotation range requested by the command.
        [<JsonIgnore(Condition = JsonIgnoreCondition.Always)>]
        member this.LineRange = { StartLine = this.StartLine; EndLine = this.EndLine }

        /// Validates annotation request fields before command execution builds line attribution.
        member this.Validate() =
            [
                if isNull this.ReferenceTypes then
                    "ReferenceTypes must not be null."

                match validateLineRange this.LineRange with
                | Ok() -> ()
                | Error errors -> yield! errors

                match validateMaxReferences this.MaxReferences with
                | Ok() -> ()
                | Error errors -> yield! errors
            ]
            |> function
                | [] -> Ok()
                | errors -> Error errors

    /// Parameters for the /branch/get endpoint.
    type GetBranchParameters() =
        inherit BranchQueryParameters()
        member val public IncludeDeleted = false with get, set
        /// Ask /branch/get to identify the latest Reference only when it can protect a no-op Switch.
        member val public IncludeSwitchSaveProtection = false with get, set

    /// Represents list contents parameters.
    type ListContentsParameters() =
        inherit BranchHashQueryParameters()
        member val public Pattern = String.Empty with get, set
        member val public ShowDirectories = true with get, set
        member val public ShowFiles = true with get, set
        member val public ForceRecompute = false with get, set

    /// Parameters for the /branch/switch endpoint.
    type SwitchParameters() =
        inherit BranchHashQueryParameters()

    /// Parameters for the /branch/getVersion endpoint.
    type GetBranchVersionParameters() =
        inherit BranchHashQueryParameters()
        member val public IncludeDeleted = false with get, set
