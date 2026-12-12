-- M18-B's verification: whose rights read the document a delivery carries ("reader", the reader's key: kind, id and
-- token; the system's for a webhook from configuration; null when the delivery carries no document). A webhook whose
-- reader changes withholds the documents its undelivered deliveries hold, a redelivery does the same, and the sender
-- withholds a document read with other rights than the webhook's reader's when it sends, so a document read with one
-- person's rights never goes to a URL someone else chose. Documents stored before this column (reader null) count as
-- read by another and go without them.
ALTER TABLE webhook_deliveries ADD COLUMN reader text;
