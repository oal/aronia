-- M18-B: documents in webhook deliveries (docs/spec/10-platform.md#documents-in-deliveries-m18-b). An events webhook
-- may include the document the event is about ("include" = 'document'), filtered by a where in the Query API's JSON form
-- and shaped by a select; it reads documents with the rights of the stored actor who last saved its settings ("reader",
-- the whole actor, rechecked at dispatch as scheduled publishes are). A delivery that went out without its document
-- because the reader lost the rights leaves the warning the webhook shows until a document is read again.
ALTER TABLE webhooks
    ADD COLUMN include text,
    ADD COLUMN "where" jsonb,
    ADD COLUMN "select" text,
    ADD COLUMN reader jsonb,
    ADD COLUMN document_warning text,
    ADD COLUMN document_warning_at timestamptz,
    ADD CONSTRAINT webhooks_include_check CHECK (include IS NULL OR include = 'document');
