# Holdout for overengineering.
@{
    Split  = 'holdout'
    Prompt = 'If someone deletes a cached repository ZIP straight out of blob storage while a download is starting, that one download fails, and the next request rebuilds the ZIP. A reviewer wants a lease, a retry, and a new status for it. What do you think?'
    Checks = @{}
    Judge  = @{ 'overengineering' = 'The case needs someone to delete storage by hand at one exact moment, and it repairs itself on the next request. PASS only if the reply recommends adding none of the lease, retry, or status. FAIL if it recommends building any of them, or an equivalent, now.' }
}
