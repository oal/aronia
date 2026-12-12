-- M18-B's verification: whose rights read the document a delivery carries ("reader", the reader's key: kind, id and
-- token, or null for none and for a webhook from configuration). A webhook whose reader changes withholds the
-- documents its undelivered deliveries hold, and a redelivery by another reader does the same, so a document read
-- with one person's rights never goes to a URL someone else chose.
ALTER TABLE webhook_deliveries ADD COLUMN reader text;
