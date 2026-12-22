-- A layer's own mounts: a row or two among the routes it derives for every page below what it moves. Each page projected again
-- in the layer asks for them, which read all of the layer's routes each time.
CREATE INDEX draft_routes_mount ON draft_routes (layer_id, site_id, locale, anchor_key) WHERE kind = 'mount';
