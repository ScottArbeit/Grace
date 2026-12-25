namespace Grace.Shared.Validation

open Grace.Shared
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
open System
open System.Collections.Generic
open System.Text.RegularExpressions
open System.Threading.Tasks

/// Contains common helpers.
module Common =

    /// Contains guid helpers.
    module Guid =

        /// Validates that a string is a valid Guid, and is not Guid.Empty.
        let isValidAndNotEmptyGuid<'T when 'T :> IErrorDiscriminatedUnion> (s: string) (error: 'T) =
            if not <| String.IsNullOrEmpty(s) then
                let mutable guid = Guid.Empty

                if Guid.TryParse(s, &guid) && guid <> Guid.Empty then
                    Ok() |> returnValueTask
                else
                    Error error |> returnValueTask
            else
                Ok() |> returnValueTask

        /// Validates that a guid is not Guid.Empty.
        let isNotEmpty<'T when 'T :> IErrorDiscriminatedUnion> (guid: Guid) (error: 'T) =
            if guid = Guid.Empty then
                Error error |> returnValueTask
            else
                Ok() |> returnValueTask

    /// Contains number helpers.
    module Number =

        /// Validates that the given number is positive.
        let isPositiveOrZero<'T when 'T :> IErrorDiscriminatedUnion> (n: double) (error: 'T) =
            if n >= 0.0 then Ok() |> returnValueTask else Error error |> returnValueTask

        /// Validates that a number is found between the supplied lower and upper bounds.
        let isWithinRange<'T, 'U when 'T: comparison and 'U :> IErrorDiscriminatedUnion> (n: 'T) (lower: 'T) (upper: 'T) (error: 'U) =
            if lower <= n && n <= upper then
                Ok() |> returnValueTask
            else
                Error error |> returnValueTask

    /// Contains string helpers.
    module String =

        /// Checks that the provided string is a valid Grace name (i.e. it matches GraceNameRegex).
        let isValidGraceName<'T when 'T :> IErrorDiscriminatedUnion> (name: string) (error: 'T) =
            if
                String.IsNullOrEmpty(name)
                || Constants.GraceNameRegex.IsMatch(name)
            then
                Ok() |> returnValueTask
            else
                Error error |> returnValueTask

        /// Validates that a string is not empty or null.
        let isNotEmpty<'T when 'T :> IErrorDiscriminatedUnion> (s: string) (error: 'T) =
            if String.IsNullOrEmpty(s) then
                Error error |> returnValueTask
            else
                Ok() |> returnValueTask

        /// Validates that a string is either empty or a valid SHA-256 hash prefix value.
        ///
        /// Regex: ^[0-9a-fA-F]{2,64}\z
        let isEmptyOrValidSha256Hash<'T when 'T :> IErrorDiscriminatedUnion> (s: string) (error: 'T) =
            if
                String.IsNullOrEmpty(s)
                || Constants.Sha256Regex.IsMatch(s)
            then
                Ok() |> returnValueTask
            else
                Error error |> returnValueTask

        /// Validates that a string is a valid SHA-256 hash prefix value.
        ///
        /// Regex: ^[0-9a-fA-F]{2,64}\z
        let isValidSha256Hash<'T when 'T :> IErrorDiscriminatedUnion> (s: string) (error: 'T) =
            if Constants.Sha256Regex.IsMatch(s) then
                Ok() |> returnValueTask
            else
                Error error |> returnValueTask

        /// Validates that a string is either empty or a valid SHA-256 hash prefix value.
        ///
        /// Regex: ^[0-9a-fA-F]{2,64}\z
        let isEmptyOrValidSha256HashPrefix<'T when 'T :> IErrorDiscriminatedUnion> (s: string) (error: 'T) = isEmptyOrValidSha256Hash s error

        /// Validates that a string is a valid SHA-256 hash prefix value.
        ///
        /// Regex: ^[0-9a-fA-F]{2,64}\z
        let isValidSha256HashPrefix<'T when 'T :> IErrorDiscriminatedUnion> (s: string) (error: 'T) = isValidSha256Hash s error

        /// Validates that a string is a lowercase full SHA-256 version hash value.
        ///
        /// Regex: ^[0-9a-f]{64}\z
        let isValidSha256VersionHash<'T when 'T :> IErrorDiscriminatedUnion> (s: string) (error: 'T) =
            if Constants.Sha256FullHashRegex.IsMatch(s) then
                Ok() |> returnValueTask
            else
                Error error |> returnValueTask

        /// Validates that a string is a valid BLAKE3 hash prefix value.
        ///
        /// Regex: ^[0-9a-fA-F]{2,64}\z
        let isValidBlake3HashPrefix<'T when 'T :> IErrorDiscriminatedUnion> (s: string) (error: 'T) =
            if Constants.Blake3HashPrefixRegex.IsMatch(s) then
                Ok() |> returnValueTask
            else
                Error error |> returnValueTask

        /// Validates that a string is either empty or a valid BLAKE3 hash prefix value.
        ///
        /// Regex: ^[0-9a-fA-F]{2,64}\z
        let isEmptyOrValidBlake3HashPrefix<'T when 'T :> IErrorDiscriminatedUnion> (s: string) (error: 'T) =
            if
                String.IsNullOrEmpty(s)
                || Constants.Blake3HashPrefixRegex.IsMatch(s)
            then
                Ok() |> returnValueTask
            else
                Error error |> returnValueTask

        /// Validates that a string is a lowercase full BLAKE3 version hash value.
        ///
        /// Regex: ^[0-9a-f]{64}\z
        let isValidBlake3VersionHash<'T when 'T :> IErrorDiscriminatedUnion> (s: string) (error: 'T) =
            if Constants.Blake3FullHashRegex.IsMatch(s) then
                Ok() |> returnValueTask
            else
                Error error |> returnValueTask

        /// Validates that a string is not null, and is no longer than the specified length.
        let maxLength<'T when 'T :> IErrorDiscriminatedUnion> (s: string) (maxLength: int) (error: 'T) =
            if isNull s || s.Length > maxLength then
                Error error |> returnValueTask
            else
                Ok() |> returnValueTask

    /// Contains discriminated union helpers.
    module DiscriminatedUnion =

        /// Validates that a string is a member of the supplied discriminated union type.
        let isMemberOf<'T, 'U when 'U :> IErrorDiscriminatedUnion> (s: string) (error: 'U) =
            match Utilities.discriminatedUnionFromString<'T> (s) with
            | Some _ -> Ok() |> returnValueTask
            | None -> Error error |> returnValueTask

    /// Contains input helpers.
    module Input =

        /// Validates that we have a value for either the supplied id, or the supplied name.
        let eitherIdOrNameMustBeProvided<'T when 'T :> IErrorDiscriminatedUnion> id name (error: 'T) =
            if
                String.IsNullOrEmpty(id)
                && String.IsNullOrEmpty(name)
            then
                Error error |> returnValueTask
            else
                Ok() |> returnValueTask

        /// Validates that a list is not null, and is non-empty.
        let listIsNonEmpty<'T, 'U when 'U :> IErrorDiscriminatedUnion> (list: IEnumerable<'T>) (error: 'U) =
            if isNull list || Seq.isEmpty list then
                Error error |> returnValueTask
            else
                Ok() |> returnValueTask

        /// Validates that one of the values passed in the array is not null, if it's a string, it's not empty, and if it's a Guid, it's not Guid.Empty.
        let oneOfTheseValuesMustBeProvided<'T when 'T :> IErrorDiscriminatedUnion> (values: Object array) (error: 'T) =
            match values
                  |> Array.tryFind (fun value ->
                      match value with
                      | null -> false
                      | :? string as s -> not <| String.IsNullOrEmpty(s)
                      | :? Guid as g -> g <> Guid.Empty
                      | _ -> true)
                with
            | Some _ -> Ok() |> returnValueTask
            | None -> Error error |> returnValueTask
