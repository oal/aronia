-- The find keys of about 50 entries at once can be estimated above jit_above_cost, and compiling the statement took many times as long
-- as running it (#452). A setting of the function's own holds for every caller, and costs next to nothing beside the search_path it
-- already sets. CREATE OR REPLACE FUNCTION drops it: a later version of the function sets it again.
ALTER FUNCTION refresh_entry_find_keys(uuid[], text[]) SET jit = off;
