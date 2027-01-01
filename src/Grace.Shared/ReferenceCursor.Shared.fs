namespace Grace.Shared

open Grace.Types
open System

/// Keep cursor encoding and ordering together. Fractional seconds are not lexically ordered.
module internal ReferenceCursor =
    let private referenceEventCursorPrefix = "reference-v1:"

    /// Encode the persisted creation time, including on exact retries.
    let encode (createdAt: NodaTime.Instant) = $"{referenceEventCursorPrefix}{NodaTime.Text.InstantPattern.ExtendedIso.Format createdAt}"

    /// Reject malformed or unsupported cursor versions before comparing their positions.
    let parse (eventCursor: string) =
        if String.IsNullOrWhiteSpace eventCursor then
            Error Reference.ReferenceReplayCursorFailure.Malformed
        elif eventCursor.StartsWith(referenceEventCursorPrefix, StringComparison.Ordinal) then
            let parsed = NodaTime.Text.InstantPattern.ExtendedIso.Parse(eventCursor.Substring(referenceEventCursorPrefix.Length))

            if parsed.Success then
                Ok parsed.Value
            else
                Error Reference.ReferenceReplayCursorFailure.Malformed
        elif
            eventCursor.StartsWith("branch-event-", StringComparison.Ordinal)
            || eventCursor.StartsWith("reference-", StringComparison.Ordinal)
        then
            Error Reference.ReferenceReplayCursorFailure.UnsupportedVersion
        else
            Error Reference.ReferenceReplayCursorFailure.Malformed
