-- entries.find of every type by last edit (the admin's list of a site, newest first): the other indexes by last edit start with a
-- type, so such a page sorted every entry. The entries' own rows alone; the site and the type come last, checked in the index, since
-- a list can be of every site and of several types.
CREATE INDEX entry_find_keys_view_edited ON entry_find_keys (lifecycle, shared, edited_at, entry_id, site_id, type) WHERE locale = '';
