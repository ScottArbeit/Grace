namespace Grace.CLI

open Grace.Shared
open Grace.Shared.Utilities

/// Groups the log command parser, handlers, and output helpers.
module Log =

    /// Models log level values passed between the parser and log handlers.
    type LogLevel =
        | Verbose

    /// Configures CLI logging so command output stays separate from diagnostic events.
    let Log (level: LogLevel) (message: string) =
        printfn $"({getCurrentInstantExtended ()} {Utilities.getDiscriminatedUnionFullName level}) {message}"

    /// Configures CLI logging so command output stays separate from diagnostic events.
    let LogVerbose (message: string) = Log LogLevel.Verbose message
