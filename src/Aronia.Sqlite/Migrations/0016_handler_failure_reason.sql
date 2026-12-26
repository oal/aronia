-- Why an event handler's last attempt at an event waited for another operation (changesetBusy, writeBusy); null for a
-- failure of the handler's own. Views and the admin tell a wait from a failure by it, never by the error's text.
ALTER TABLE handler_failures ADD COLUMN reason TEXT;
