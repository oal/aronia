-- A layer's own mounts (Postgres' migration 0018).
CREATE INDEX draft_routes_mount ON draft_routes (layer_id, site_id, locale, anchor_key) WHERE (kind = 'mount');
