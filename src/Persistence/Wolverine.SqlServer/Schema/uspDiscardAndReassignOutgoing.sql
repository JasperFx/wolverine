CREATE PROCEDURE %SCHEMA%.uspDiscardAndReassignOutgoing
    @discards %SCHEMA%.EnvelopeIdList READONLY,
    @reassigned %SCHEMA%.EnvelopeIdList READONLY,
    @ownerId INT

AS

DELETE
FROM %SCHEMA%.wolverine_outgoing_envelopes
WHERE id IN (SELECT id FROM @discards);

-- GH-6215: a node claims only the rows that are still unowned. Releasing rows back to any node (0) is unconditional
UPDATE %SCHEMA%.wolverine_outgoing_envelopes
SET owner_id = @ownerId
WHERE id IN (SELECT id FROM @reassigned)
  AND (@ownerId = 0 OR owner_id = 0);
