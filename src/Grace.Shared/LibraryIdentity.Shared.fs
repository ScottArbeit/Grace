namespace Grace.Shared

open System
open System.Security.Cryptography
open System.Text

/// Compiled into the actors and CLI so a lost Prepare reply never requires a new session identity.
module internal LibraryIdentity =
    /// Derives a stable UUID from repository, operation and purpose.
    let deterministicGuid repositoryId operationId purpose =
        let bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"Grace.Library.v1:{repositoryId:D}:{operationId:D}:{purpose}"))
        let value = bytes[0..15]
        value[6] <- (value[6] &&& 0x0Fuy) ||| 0x50uy
        value[8] <- (value[8] &&& 0x3Fuy) ||| 0x80uy
        Guid value
