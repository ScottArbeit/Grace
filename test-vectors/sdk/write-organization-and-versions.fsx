// dotnet build src/Grace.Types/Grace.Types.fsproj -c Release -p:CopyLocalLockFileAssemblies=true
// dotnet fsi test-vectors/sdk/write-organization-and-versions.fsx
#I "../../src/Grace.Types/bin/Release/net11.0"
#r "NodaTime.dll"
#r "Grace.Types.dll"

open System
open System.Text.Json
open Grace.Shared
open Grace.Types.Common
open Grace.Types.Organization
open Grace.Types.Reference
open Grace.Types.Branch
open NodaTime

/// Fixed fabricated values keep the two clients on identical inputs.
let created = Instant.FromUtc(2026, 7, 1, 9, 0, 0)

let updated =
    Instant.FromUtc(2026, 7, 2, 10, 11, 12) + Duration.FromMilliseconds(345L)

let id n =
    Guid.Parse(sprintf "17570000-0000-4000-8000-%012d" n)

let org =
    { OrganizationDto.Default with
        OrganizationName = OrganizationName "sample-clock"
        OrganizationId = id 2
        OwnerId = id 1
        CreatedAt = created
        UpdatedAt = Some updated
    }

/// Fabricate metadata without opening any file or storage location.
let file (name: string) digit binary size =
    let item =
        FileVersion.CreateWithHashes
            (RelativePath name)
            (Sha256Hash(String(digit, 64)))
            (Blake3Hash(String(digit, 64)))
            ""
            binary
            size

    item.CreatedAt <- created
    item

let text = file "notes/readme.txt" 'a' false 17L
let empty = file "notes/blank.txt" 'b' false 0L
let zeroBinary = file "notes/zero.bin" 'c' true 0L

/// An empty collection exposes the DirectoryVersion defaults even if nested files cannot decode.
let directory n (path: string) digit (files: FileVersion list) =
    let size = files |> List.sumBy (fun f -> f.Size)

    let item =
        DirectoryVersion.CreateWithHashes
            (id n)
            (id 1)
            (id 2)
            (id 3)
            (RelativePath path)
            (Sha256Hash(String(digit, 64)))
            (Blake3Hash(String(digit, 64)))
            (ResizeArray())
            (ResizeArray(files))
            size

    item.CreatedAt <- created
    item

let samples =
    dict
        [
            "UpdatedOrganization", box org
            "EmptyDirectory", box (directory 4 "vacant" 'd' [])
            "MixedDirectory", box (directory 5 "notes" 'e' [ text; empty ])
            "Text", box text
            "EmptyText", box empty
            "ZeroBinary", box zeroBinary
        ]

IO.File.WriteAllText(
    IO.Path.Combine(__SOURCE_DIRECTORY__, "organization-and-versions.json"),
    JsonSerializer.Serialize(samples, Constants.JsonSerializerOptions)
)

/// Use a complete promotion as the base and link the new Rebase to it.
let promotion =
    { ReferenceDto.Default with
        ReferenceId = id 6
        OwnerId = id 1
        OrganizationId = id 2
        RepositoryId = id 3
        BranchId = id 7
        DirectoryId = id 5
        ReferenceType = ReferenceType.Promotion
        Sha256Hash = Sha256Hash(String('e', 64))
        Blake3Hash = Blake3Hash(String('e', 64))
        CreatedAt = created
    }

let rebase =
    { promotion with
        ReferenceId = id 8
        ReferenceType = ReferenceType.Rebase
        Links = [ ReferenceLinkType.BasedOn promotion.ReferenceId ]
        CreatedAt = updated
    }

let branch =
    { BranchDto.Default with
        BranchName = BranchName "sample"
        BranchId = id 7
        OwnerId = id 1
        OrganizationId = id 2
        RepositoryId = id 3
        BasedOn = promotion
        LatestPromotion = promotion
        LatestReference = rebase
        CreatedAt = created
        UpdatedAt = Some updated
    }

IO.File.WriteAllText(
    IO.Path.Combine(__SOURCE_DIRECTORY__, "branch-rebased.json"),
    JsonSerializer.Serialize(branch, Constants.JsonSerializerOptions)
)
