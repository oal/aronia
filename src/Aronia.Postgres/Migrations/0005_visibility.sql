-- M20-A, entry visibility (docs/spec/09-security.md#visibility, ADR 0032). An entry's visibility is content: drafted in a
-- changeset as a 'visibility' change (like a move), and in the shared draft written here at once, through the publishing
-- pipeline for an entry that is live (like moving a published page).
--   entries.visibility            the entry's own visibility as the shared draft has it (the published one for a live
--                                 entry): 'public', or one requirement in the read model's text form (names joined by '|',
--                                 any of which admits a reader: 'signedIn', 'members|staff')
--   entries.effective_visibility  what the read model's documents carry: its own, its type's minimum and, for a placed tree
--                                 page, its parent's effective visibility (requirements joined by '&', all of which must
--                                 hold). Written by publishing (and schema actions), which recompute a page's subtree
--                                 when its own changes or it moves.
--   versions.visibility           the own visibility an invariant part's published version went live with
ALTER TABLE entries ADD COLUMN visibility text NOT NULL DEFAULT 'public';
ALTER TABLE entries ADD COLUMN effective_visibility text NOT NULL DEFAULT 'public';
ALTER TABLE versions ADD COLUMN visibility text;

ALTER TABLE changes DROP CONSTRAINT changes_kind_check;
ALTER TABLE changes ADD CONSTRAINT changes_kind_check CHECK (kind IN ('create', 'move', 'unpublish', 'delete', 'restore', 'visibility'));

-- Whether a reader who unlocks seen ('public', 'signedIn' and its groups) is admitted by a visibility in the read model's
-- text form: every requirement (split on '&') names something it unlocks (split on '|'). A single name, the only form
-- before M20, is the plain comparison. Aronia.Content.VisibilityRule.Admits is the same rule.
CREATE FUNCTION visibility_admits(v text, seen text[]) RETURNS boolean
LANGUAGE sql IMMUTABLE PARALLEL SAFE STRICT
AS $$
    SELECT v = ANY (seen) OR ((strpos(v, '|') > 0 OR strpos(v, '&') > 0)
        AND NOT EXISTS (SELECT 1 FROM unnest(string_to_array(v, '&')) AS r(requirement) WHERE NOT (string_to_array(r.requirement, '|') && seen)))
$$;
