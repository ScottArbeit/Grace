namespace Grace.Shared.Resources

open NodaTime
open System
open Microsoft.FSharp.Reflection

/// Contains text helpers.
module Text =

    /// Represents string resource name.
    type StringResourceName =
        | AssignIsDisabled
        | Blake3HashIsRequired
        | Branch
        | BranchAlreadyExists
        | BranchDoesNotExist
        | BranchIdDoesNotExist
        | BranchIdIsRequired
        | BranchIdsAreRequired
        | BranchIsNotBasedOnLatestPromotion
        | BranchNameAlreadyExists
        | BranchNameIsRequired
        | CheckpointIsDisabled
        | CommitIsDisabled
        | ContributorOwnedWorkIsNotEnabled
        | CreatingNewDirectoryVersions
        | CreatingSaveReference
        | DeleteReasonIsRequired
        | DescriptionIsRequired
        | DescriptionIsTooLong
        | DirectoryAlreadyExists
        | DirectoryDoesNotExist
        | DirectorySha256HashAlreadyExists
        | DuplicateCorrelationId
        | EitherBranchIdOrBranchNameIsRequired
        | EitherDirectoryVersionIdOrSha256HashRequired
        | EitherOrganizationIdOrOrganizationNameIsRequired
        | EitherOwnerIdOrOwnerNameIsRequired
        | EitherRepositoryIdOrRepositoryNameIsRequired
        | EitherToBranchIdOrToBranchNameIsRequired
        | ExceptionCaught
        | ExternalIsDisabled
        | FailedCommunicatingWithObjectStorage
        | FailedCreatingEmptyDirectoryVersion
        | FailedCreatingInitialBranch
        | FailedRebasingInitialBranch
        | FailedCreatingInitialPromotion
        | FailedToAddReference
        | FailedToGetUploadUrls
        | FailedToRetrieveBranch
        | FailedUploadingFilesToObjectStorage
        | FailedWhileApplyingEvent
        | FailedWhileSavingEvent
        | FileNotFoundInObjectStorage
        | FileSha256HashDoesNotMatch
        | FilesMustNotBeEmpty
        | GettingLatestVersion
        | GettingCurrentBranch
        | GraceConfigFileNotFound
        | IndexFileNotFound
        | InitialPromotionMessage
        | InterprocessFileDeleted
        | InvalidBranchId
        | InvalidBranchName
        | InvalidBlake3Hash
        | InvalidCheckpointDaysValue
        | InvalidConflictResolutionPolicy
        | InvalidDiffCacheDaysValue
        | InvalidDirectoryVersionCacheDaysValue
        | InvalidDirectoryPath
        | InvalidDirectoryVersionId
        | InvalidLogicalDeleteDaysValue
        | InvalidMaxCountValue
        | InvalidNewName
        | InvalidObjectStorageProvider
        | InvalidOrganizationId
        | InvalidOrganizationName
        | InvalidOrganizationType
        | InvalidOwnerId
        | InvalidOwnerName
        | InvalidOwnerType
        | InvalidReferenceId
        | InvalidReferenceType
        | InvalidRepositoryId
        | InvalidRepositoryName
        | InvalidRepositoryStatus
        | InvalidSaveDaysValue
        | InvalidSearchVisibility
        | InvalidServerApiVersion
        | InvalidSha256Hash
        | InvalidSha256VersionHash
        | InvalidSize
        | InvalidVisibilityValue
        | PromotionIsDisabled
        | PromotionNotAvailableBecauseThereAreNoPromotableReferences
        | MessageIsRequired
        | NotImplemented
        | ObjectCacheFileNotFound
        | ObjectStorageException
        | Organization
        | OrganizationIdAlreadyExists
        | OrganizationNameAlreadyExists
        | OrganizationContainsRepositories
        | OrganizationDoesNotExist
        | OrganizationIdDoesNotExist
        | OrganizationIdIsRequired
        | OrganizationIsDeleted
        | OrganizationIsNotDeleted
        | OrganizationNameIsRequired
        | OrganizationTypeIsRequired
        | Owner
        | OwnerContainsOrganizations
        | OwnerDoesNotExist
        | OwnerIdDoesNotExist
        | OwnerIdAlreadyExists
        | OwnerIdIsRequired
        | OwnerIsDeleted
        | OwnerIsNotDeleted
        | OwnerNameAlreadyExists
        | OwnerNameIsRequired
        | OwnerTypeIsRequired
        | ParentBranchDoesNotAllowPromotions
        | ParentBranchDoesNotExist
        | ReadingGraceStatus
        | ReferenceAlreadyExists
        | ReferenceIdDoesNotExist
        | ReferenceIdsAreRequired
        | ReferenceTypeMustBeProvided
        | RelativePathMustNotBeEmpty
        | Repository
        | RepositoryContainsBranches
        | RepositoryDoesNotExist
        | RepositoryIdAlreadyExists
        | RepositoryIdDoesNotExist
        | RepositoryIdIsRequired
        | RepositoryIsAlreadyInitialized
        | RepositoryIsDeleted
        | RepositoryIsNotDeleted
        | RepositoryIsNotEmpty
        | RepositoryNameIsRequired
        | RepositoryNameAlreadyExists
        | SaveIsDisabled
        | SavingDirectoryVersions
        | ScanningWorkingDirectory
        | SearchVisibilityIsRequired
        | ServerRequestsMustIncludeXCorrelationIdHeader
        | Sha256HashDoesNotExist
        | Sha256HashDoesNotMatch
        | Sha256HashIsRequired
        | Sha256VersionHashIsRequired
        | StringIsTooLong
        | TagIsDisabled
        | TestFailed
        | UnknownObjectStorageProvider
        | UpdatingWorkingDirectory
        | UploadingFiles
        | ValueMustBePositive
        | WritingGraceStatusFile

    /// Computes text for how long ago an instant was.
    ///
    /// You can pass the two instants in either order. The language code should be a two-letter language code, such as "en" or "es".
    let ago language (instant: Instant) =
        let instant2 = SystemClock.Instance.GetCurrentInstant()

        let since = if instant2 > instant then instant2.Minus(instant) else instant.Minus(instant2)

        let totalSeconds = since.TotalSeconds
        let totalMinutes = since.TotalMinutes
        let totalHours = since.TotalHours
        let totalDays = since.TotalDays

        match language with
        | "en" -> (* English *)
            if totalSeconds < 2.0 then $"1 second ago"
            elif totalSeconds < 60.0 then $"{Math.Floor(totalSeconds):F0} seconds ago"
            elif totalMinutes < 2.0 then $"1 minute ago"
            elif totalMinutes < 60.0 then $"{Math.Floor(totalMinutes):F0} minutes ago"
            elif totalHours < 2.0 then $"1 hour ago"
            elif totalHours < 24.0 then $"{Math.Floor(totalHours):F0} hours ago"
            elif totalDays < 2.0 then $"1 day ago"
            elif totalDays < 30.0 then $"{Math.Floor(totalDays):F0} days ago"
            elif totalDays < 60.0 then $"1 month ago"
            elif totalDays < 365.25 then $"{Math.Floor(totalDays / 30.0):F0} months ago"
            elif totalDays < 730.5 then $"1 year ago"
            else $"{Math.Floor(totalDays / 365.25):F0} years ago"
        | "zh" -> (* Chinese *)
            if totalSeconds < 2.0 then $"1 秒前"
            elif totalSeconds < 60.0 then $"{Math.Floor(totalSeconds):F0} 秒前"
            elif totalMinutes < 2.0 then $"1 分钟前"
            elif totalMinutes < 60.0 then $"{Math.Floor(totalMinutes):F0} 分钟前"
            elif totalHours < 2.0 then $"1 小时前"
            elif totalHours < 24.0 then $"{Math.Floor(totalHours):F0} 小时前"
            elif totalDays < 2.0 then $"1 天前"
            elif totalDays < 30.0 then $"{Math.Floor(totalDays):F0} 天前"
            elif totalDays < 60.0 then $"1 个月前"
            elif totalDays < 365.25 then $"{Math.Floor(totalDays / 30.0):F0} 个月前"
            elif totalDays < 730.5 then $"1 年前"
            else $"{Math.Floor(totalDays / 365.25):F0} 年前"
        | "ja" -> (* Japanese *)
            if totalSeconds < 2.0 then $"1 秒前"
            elif totalSeconds < 60.0 then $"{Math.Floor(totalSeconds):F0} 秒前"
            elif totalMinutes < 2.0 then $"1 分前"
            elif totalMinutes < 60.0 then $"{Math.Floor(totalMinutes):F0} 分前"
            elif totalHours < 2.0 then $"1 時間前"
            elif totalHours < 24.0 then $"{Math.Floor(totalHours):F0} 時間前"
            elif totalDays < 2.0 then $"1 日前"
            elif totalDays < 30.0 then $"{Math.Floor(totalDays):F0} 日前"
            elif totalDays < 60.0 then $"1 ヶ月前"
            elif totalDays < 365.25 then $"{Math.Floor(totalDays / 30.0):F0} ヶ月前"
            elif totalDays < 730.5 then $"1 年前"
            else $"{Math.Floor(totalDays / 365.25):F0} 年前"
        | "ru" -> (* Russian *)
            if totalSeconds < 2.0 then $"1 секунду назад"
            elif totalSeconds < 60.0 then $"{Math.Floor(totalSeconds):F0} секунд назад"
            elif totalMinutes < 2.0 then $"1 минуту назад"
            elif totalMinutes < 60.0 then $"{Math.Floor(totalMinutes):F0} минут назад"
            elif totalHours < 2.0 then $"1 час назад"
            elif totalHours < 24.0 then $"{Math.Floor(totalHours):F0} часов назад"
            elif totalDays < 2.0 then $"1 день назад"
            elif totalDays < 30.0 then $"{Math.Floor(totalDays):F0} дней назад"
            elif totalDays < 60.0 then $"1 месяц назад"
            elif totalDays < 365.25 then $"{Math.Floor(totalDays / 30.0):F0} месяцев назад"
            elif totalDays < 730.5 then $"1 год назад"
            else $"{Math.Floor(totalDays / 365.25):F0} лет назад"
        | "uk" -> (* Ukrainian *)
            if totalSeconds < 2.0 then $"1 секунду тому"
            elif totalSeconds < 60.0 then $"{Math.Floor(totalSeconds):F0} секунд тому"
            elif totalMinutes < 2.0 then $"1 хвилину тому"
            elif totalMinutes < 60.0 then $"{Math.Floor(totalMinutes):F0} хвилин тому"
            elif totalHours < 2.0 then $"1 годину тому"
            elif totalHours < 24.0 then $"{Math.Floor(totalHours):F0} годин тому"
            elif totalDays < 2.0 then $"1 день тому"
            elif totalDays < 30.0 then $"{Math.Floor(totalDays):F0} днів тому"
            elif totalDays < 60.0 then $"1 місяць тому"
            elif totalDays < 365.25 then $"{Math.Floor(totalDays / 30.0):F0} місяців тому"
            elif totalDays < 730.5 then $"1 рік тому"
            else $"{Math.Floor(totalDays / 365.25):F0} років тому"
        | "hu" -> (* Hungarian *)
            if totalSeconds < 2.0 then $"1 másodperce"
            elif totalSeconds < 60.0 then $"{Math.Floor(totalSeconds):F0} másodperce"
            elif totalMinutes < 2.0 then $"1 perce"
            elif totalMinutes < 60.0 then $"{Math.Floor(totalMinutes):F0} perce"
            elif totalHours < 2.0 then $"1 órája"
            elif totalHours < 24.0 then $"{Math.Floor(totalHours):F0} órája"
            elif totalDays < 2.0 then $"1 napja"
            elif totalDays < 30.0 then $"{Math.Floor(totalDays):F0} napja"
            elif totalDays < 60.0 then $"1 hónapja"
            elif totalDays < 365.25 then $"{Math.Floor(totalDays / 30.0):F0} hónapja"
            elif totalDays < 730.5 then $"1 éve"
            else $"{Math.Floor(totalDays / 365.25):F0} éve"
        | "pt" -> (* Portuguese *)
            if totalSeconds < 2.0 then $"1 segundo atrás"
            elif totalSeconds < 60.0 then $"{Math.Floor(totalSeconds):F0} segundos atrás"
            elif totalMinutes < 2.0 then $"1 minuto atrás"
            elif totalMinutes < 60.0 then $"{Math.Floor(totalMinutes):F0} minutos atrás"
            elif totalHours < 2.0 then $"1 hora atrás"
            elif totalHours < 24.0 then $"{Math.Floor(totalHours):F0} horas atrás"
            elif totalDays < 2.0 then $"1 dia atrás"
            elif totalDays < 30.0 then $"{Math.Floor(totalDays):F0} dias atrás"
            elif totalDays < 60.0 then $"1 mês atrás"
            elif totalDays < 365.25 then $"{Math.Floor(totalDays / 30.0):F0} meses atrás"
            elif totalDays < 730.5 then $"1 ano atrás"
            else $"{Math.Floor(totalDays / 365.25):F0} anos atrás"
        | "it" -> (* Italian *)
            if totalSeconds < 2.0 then $"1 secondo fa"
            elif totalSeconds < 60.0 then $"fa {Math.Floor(totalSeconds):F0} secondi"
            elif totalMinutes < 2.0 then $"fa 1 minuto"
            elif totalMinutes < 60.0 then $"fa {Math.Floor(totalMinutes):F0} minuti"
            elif totalHours < 2.0 then $"fa 1 ora"
            elif totalHours < 24.0 then $"fa {Math.Floor(totalHours):F0} ore"
            elif totalDays < 2.0 then $"fa 1 giorno"
            elif totalDays < 30.0 then $"fa {Math.Floor(totalDays):F0} giorni"
            elif totalDays < 60.0 then $"fa 1 mese"
            elif totalDays < 365.25 then $"fa {Math.Floor(totalDays / 30.0):F0} mesi"
            elif totalDays < 730.5 then $"fa 1 anno"
            else $"fa {Math.Floor(totalDays / 365.25):F0} anni"
        | "es" -> (* Spanish *)
            if totalSeconds < 2.0 then $"hace 1 segundo"
            elif totalSeconds < 60.0 then $"hace {Math.Floor(totalSeconds):F0} segundos"
            elif totalMinutes < 2.0 then $"hace 1 minuto"
            elif totalMinutes < 60.0 then $"hace {Math.Floor(totalMinutes):F0} minutos"
            elif totalHours < 2.0 then $"hace 1 hora"
            elif totalHours < 24.0 then $"hace {Math.Floor(totalHours):F0} horas"
            elif totalDays < 2.0 then $"hace 1 día"
            elif totalDays < 30.0 then $"hace {Math.Floor(totalDays):F0} días"
            elif totalDays < 60.0 then $"hace 1 mes"
            elif totalDays < 365.25 then $"hace {Math.Floor(totalDays / 30.0):F0} meses"
            elif totalDays < 730.5 then $"hace 1 año"
            else $"hace {Math.Floor(totalDays / 365.25):F0} años"
        | "de" -> (* German *)
            if totalSeconds < 2.0 then $"vor 1 Sekunde"
            elif totalSeconds < 60.0 then $"vor {Math.Floor(totalSeconds):F0} Sekunden"
            elif totalMinutes < 2.0 then $"vor 1 Minute"
            elif totalMinutes < 60.0 then $"vor {Math.Floor(totalMinutes):F0} Minuten"
            elif totalHours < 2.0 then $"vor 1 Stunde"
            elif totalHours < 24.0 then $"vor {Math.Floor(totalHours):F0} Stunden"
            elif totalDays < 2.0 then $"vor 1 Tag"
            elif totalDays < 30.0 then $"vor {Math.Floor(totalDays):F0} Tagen"
            elif totalDays < 60.0 then $"vor 1 Monat"
            elif totalDays < 365.25 then $"vor {Math.Floor(totalDays / 30.0):F0} Monaten"
            elif totalDays < 730.5 then $"vor 1 Jahr"
            else $"vor {Math.Floor(totalDays / 365.25):F0} Jahren"
        | "fr" -> (* French *)
            if totalSeconds < 2.0 then $"il y a 1 seconde"
            elif totalSeconds < 60.0 then $"il y a {Math.Floor(totalSeconds):F0} secondes"
            elif totalMinutes < 2.0 then $"il y a 1 minute"
            elif totalMinutes < 60.0 then $"il y a {Math.Floor(totalMinutes):F0} minutes"
            elif totalHours < 2.0 then $"il y a 1 heure"
            elif totalHours < 24.0 then $"il y a {Math.Floor(totalHours):F0} heures"
            elif totalDays < 2.0 then $"il y a 1 jour"
            elif totalDays < 30.0 then $"il y a {Math.Floor(totalDays):F0} jours"
            elif totalDays < 60.0 then $"il y a 1 mois"
            elif totalDays < 365.25 then $"il y a {Math.Floor(totalDays / 30.0):F0} mois"
            elif totalDays < 730.5 then $"il y a 1 an"
            else $"il y a {Math.Floor(totalDays / 365.25):F0} ans"
        | _ -> (* English by default *)
            if totalSeconds < 2.0 then $"1 second ago"
            elif totalSeconds < 60.0 then $"{Math.Floor(totalSeconds):F0} seconds ago"
            elif totalMinutes < 2.0 then $"1 minute ago"
            elif totalMinutes < 60.0 then $"{Math.Floor(totalMinutes):F0} minutes ago"
            elif totalHours < 2.0 then $"1 hour ago"
            elif totalHours < 24.0 then $"{Math.Floor(totalHours):F0} hours ago"
            elif totalDays < 2.0 then $"1 day ago"
            elif totalDays < 30.0 then $"{Math.Floor(totalDays):F0} days ago"
            elif totalDays < 60.0 then $"1 month ago"
            elif totalDays < 365.25 then $"{Math.Floor(totalDays / 30.0):F0} months ago"
            elif totalDays < 730.5 then $"1 year ago"
            else $"{Math.Floor(totalDays / 365.25):F0} years ago"

    let listCases<'T> () =
        FSharpType.GetUnionCases typeof<'T>
        |> Array.map (fun c -> c.Name)

    /// Lists the case names of a discriminated union as text, separated by commas.
    ///
    /// Example: "NoConflicts, ConflictsAllowed".
    let listCasesAsString<'T> () = listCases<'T> () |> String.concat ", "
