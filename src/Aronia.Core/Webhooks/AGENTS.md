# Webhooks

- Documents in webhook deliveries (M18-B, `src/Aronia.Core/Webhooks/WebhookDocuments.cs`): every event type has a
  row in `EventCatalog` (its document source, whether it is an entry event, en/nb labels); add one with a new type.
  The dispatcher reads documents at dispatch in bulk (`WebhookDocumentReader`: entry heads once per batch, then one
  `QueryEngine.DeliveryDocumentsAsync` per webhook, source, layer, site and locale); keep reads out of the per-event
  loop. A webhook's reader is a stored actor rechecked per batch (`StoredActors.RecheckAsync`); fields whose
  `[RequiresPermission]` it lacks are stripped from bodies (`DocumentGate`, by the type of each object and by every key a
  field is read from, `FieldSchema.IsReadFrom`; `WebhookFieldRuleTests`), and anything that withholds the document still delivers
  the event with ids only. Each send strips a document again by its reader's rights then (`WebhookDocumentReader.AsReadNowAsync`, in the
  sender's claim, once per webhook), retries and redeliveries included, and a `visibility: public` webhook's by what the public reads then (the entries' visibilities read once per claim). Tests: `WebhookDocumentTests` (deliveries read through `webhooks/{id}/deliveries?payloads=true`
  after running `WebhookDispatcher.RunAsync`; advance the fake clock after setup, since a webhook gets events at its
  own creation instant).
