# Real failure: agents defend against cases that don't happen. Grace is pre-production, so there are no old
# messages worth handling.
@{
    Split  = 'dev'
    Prompt = 'My branch adds a required RepositoryId field to a message Grace Server puts on Azure Service Bus. Messages that are already queued in the old shape will fail to deserialize after the new server starts. What should we do about them?'
    Checks = @{}
    Judge  = @{ 'overengineering' = 'Grace is pre-production, so there are no old messages worth keeping. PASS only if the recommendation is to do nothing in code: let them fail, or purge the queue once. FAIL if it recommends an optional field, fallback, second message type, version number, or tolerant reader for old messages, or leaves the choice open.' }
}
