using System.Text;
using Npgsql;
using Aronia.Storage;

namespace Aronia.Postgres;

/// <summary>
/// The forms package's submissions and recipients on Postgres. Its tables are made at startup by
/// <see cref="EnsureAsync"/>; no system migration makes them. <c>SqliteFormsStore</c> answers the same: a change to
/// one is a change to both. Every read leaves out rows past their time, also before the prune job removes them.
/// </summary>
internal sealed class PostgresFormsStore(NpgsqlConnection connection, NpgsqlTransaction? transaction, PendingWrites writes)
    : PostgresStoreBase(connection, transaction, writes), IFormsStore
{
    private const string Columns =
        "id, site_id, locale, form_id, form_title, answers::text, received_at, delete_at, normal_delete_at, spam, handled_by, handled_at, success_message, success_page";

    private const string InsertColumns =
        "id, site_id, locale, form_id, form_title, answers, received_at, delete_at, normal_delete_at, spam, handled_by, handled_at, success_message, success_page";

    private static FormSubmissionRow Map(NpgsqlDataReader r) => new(
        r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetGuid(3), r.GetString(4),
        FormSubmissionJson.Deserialize(r.GetString(5)), r.GetTime(6), r.GetTime(7), r.GetTime(8), r.GetBoolean(9),
        r.GetText(10), r.GetTimeOrNull(11), r.GetString(12), r.GetText(13));

    public async ValueTask EnsureAsync(CancellationToken ct) =>
        // Hosts start together, and CREATE TABLE IF NOT EXISTS fails when two make the same table at once.
        await ExecuteAsync(
            """
            SELECT pg_advisory_xact_lock(hashtext('aronia.forms'));
            CREATE TABLE IF NOT EXISTS forms_submissions (
                id uuid PRIMARY KEY,
                site_id text NOT NULL,
                locale text NOT NULL,
                form_id uuid NOT NULL,
                form_title text NOT NULL,
                answers jsonb NOT NULL,
                received_at timestamptz NOT NULL,
                delete_at timestamptz NOT NULL,
                normal_delete_at timestamptz NOT NULL,
                spam boolean NOT NULL DEFAULT false,
                handled_by text,
                handled_at timestamptz,
                success_message text NOT NULL,
                success_page text
            );
            CREATE INDEX IF NOT EXISTS forms_submissions_form ON forms_submissions (site_id, form_id, received_at DESC, id DESC);
            CREATE INDEX IF NOT EXISTS forms_submissions_delete ON forms_submissions (delete_at);
            CREATE INDEX IF NOT EXISTS forms_submissions_handled_by ON forms_submissions (handled_by) WHERE handled_by IS NOT NULL;
            CREATE TABLE IF NOT EXISTS forms_recipients (
                form_id uuid NOT NULL,
                site_id text NOT NULL,
                position integer NOT NULL,
                email text NOT NULL,
                PRIMARY KEY (form_id, position)
            )
            """, ct).ConfigureAwait(false);

    public ValueTask<FormSubmissionRow?> GetAsync(Guid id, DateTimeOffset now, CancellationToken ct) =>
        SingleAsync($"SELECT {Columns} FROM forms_submissions WHERE id = $1 AND delete_at > $2", Map, ct, Sql.Uuid(id), Sql.Time(now));

    public async ValueTask<IReadOnlyList<FormSubmissionRow>> GetManyAsync(IReadOnlyCollection<Guid> ids, DateTimeOffset now, CancellationToken ct) =>
        ids.Count == 0 ? [] : await ListAsync($"SELECT {Columns} FROM forms_submissions WHERE id = ANY($1::uuid[]) AND delete_at > $2 ORDER BY id",
            Map, ct, Sql.UuidArray(ids), Sql.Time(now)).ConfigureAwait(false);

    public async ValueTask<FormSubmissionRow> StoreAsync(FormSubmissionRow submission, CancellationToken ct)
    {
        // A repeat of an id still within its time leaves the row alone; one past its time is replaced. The returned row
        // is always the one stored (or the one there first), so two posts at once get the same result.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var stored = await SingleAsync(
                $"""
                INSERT INTO forms_submissions AS s ({InsertColumns})
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14)
                ON CONFLICT (id) DO UPDATE SET
                    site_id = EXCLUDED.site_id, locale = EXCLUDED.locale, form_id = EXCLUDED.form_id, form_title = EXCLUDED.form_title,
                    answers = EXCLUDED.answers, received_at = EXCLUDED.received_at, delete_at = EXCLUDED.delete_at, normal_delete_at = EXCLUDED.normal_delete_at,
                    spam = EXCLUDED.spam, handled_by = EXCLUDED.handled_by, handled_at = EXCLUDED.handled_at, success_message = EXCLUDED.success_message,
                    success_page = EXCLUDED.success_page
                WHERE s.delete_at <= EXCLUDED.received_at
                RETURNING {Columns}
                """,
                Map, ct,
                Sql.Uuid(submission.Id), Sql.Text(submission.Site), Sql.Text(submission.Locale), Sql.Uuid(submission.FormId), Sql.Text(submission.FormTitle),
                Sql.Jsonb(FormSubmissionJson.Serialize(submission.Answers)), Sql.Time(submission.ReceivedAt), Sql.Time(submission.DeleteAt), Sql.Time(submission.NormalDeleteAt),
                Sql.Bool(submission.Spam), Sql.Text(submission.HandledBy), Sql.Time(submission.HandledAt), Sql.Text(submission.SuccessMessage), Sql.Text(submission.SuccessPage))
                .ConfigureAwait(false);
            if (stored is not null)
            {
                return stored;
            }
            var existing = await SingleAsync($"SELECT {Columns} FROM forms_submissions WHERE id = $1 AND delete_at > $2", Map, ct,
                Sql.Uuid(submission.Id), Sql.Time(submission.ReceivedAt)).ConfigureAwait(false);
            if (existing is not null)
            {
                return existing;
            }
            // The earlier row went away between the conflict and the read: try the insert again.
        }
        throw new InvalidOperationException("A form submission with this id could not be stored or read.");
    }

    public async ValueTask<IReadOnlyList<FormSubmissionRow>> ListAsync(string site, Guid formId, bool? spam, bool? handled,
        DateTimeOffset now, FormSubmissionPosition? after, int limit, CancellationToken ct)
    {
        if (limit <= 0)
        {
            return [];
        }
        var sql = new StringBuilder($"SELECT {Columns} FROM forms_submissions WHERE site_id = $1 AND form_id = $2 AND delete_at > $3");
        var parameters = new List<NpgsqlParameter> { Sql.Text(site), Sql.Uuid(formId), Sql.Time(now) };
        if (spam is { } onlySpam)
        {
            parameters.Add(Sql.Bool(onlySpam));
            sql.Append($" AND spam = ${parameters.Count}");
        }
        if (handled is { } isHandled)
        {
            sql.Append(isHandled ? " AND handled_at IS NOT NULL" : " AND handled_at IS NULL");
        }
        if (after is { } cursor)
        {
            parameters.Add(Sql.Time(cursor.ReceivedAt));
            var at = parameters.Count;
            parameters.Add(Sql.Uuid(cursor.Id));
            sql.Append($" AND (received_at, id) < (${at}, ${parameters.Count})");
        }
        parameters.Add(Sql.Int(limit));
        sql.Append($" ORDER BY received_at DESC, id DESC LIMIT ${parameters.Count}");
        return await ListAsync(sql.ToString(), Map, ct, [.. parameters]).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<FormSubmissionRow>> ListChronologicalAsync(string site, Guid formId, bool? spam,
        DateTimeOffset now, (DateTimeOffset ReceivedAt, Guid Id)? after, int limit, CancellationToken ct)
    {
        if (limit <= 0)
        {
            return [];
        }
        var sql = new StringBuilder($"SELECT {Columns} FROM forms_submissions WHERE site_id = $1 AND form_id = $2 AND delete_at > $3");
        var parameters = new List<NpgsqlParameter> { Sql.Text(site), Sql.Uuid(formId), Sql.Time(now) };
        if (spam is { } onlySpam)
        {
            parameters.Add(Sql.Bool(onlySpam));
            sql.Append($" AND spam = ${parameters.Count}");
        }
        if (after is { } cursor)
        {
            parameters.Add(Sql.Time(cursor.ReceivedAt));
            parameters.Add(Sql.Uuid(cursor.Id));
            sql.Append($" AND (received_at, id) > (${parameters.Count - 1}, ${parameters.Count})");
        }
        parameters.Add(Sql.Int(limit));
        sql.Append($" ORDER BY received_at ASC, id ASC LIMIT ${parameters.Count}");
        return await ListAsync(sql.ToString(), Map, ct, [.. parameters]).ConfigureAwait(false);
    }

    public async ValueTask<FormSubmissionCounts> CountAsync(string site, IReadOnlyCollection<Guid> formIds, DateTimeOffset now, CancellationToken ct)
    {
        if (formIds.Count == 0)
        {
            return new FormSubmissionCounts(0, 0, 0);
        }
        var rows = await ListAsync(
            """
            SELECT coalesce(sum(CASE WHEN spam = false THEN 1 ELSE 0 END), 0),
                   coalesce(sum(CASE WHEN spam = false AND handled_at IS NULL THEN 1 ELSE 0 END), 0),
                   coalesce(sum(CASE WHEN spam = true THEN 1 ELSE 0 END), 0)
            FROM forms_submissions
            WHERE site_id = $1 AND form_id = ANY($2::uuid[]) AND delete_at > $3
            """,
            r => new FormSubmissionCounts(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2)), ct, Sql.Text(site), Sql.UuidArray(formIds), Sql.Time(now)).ConfigureAwait(false);
        return rows[0];
    }

    public async ValueTask<IReadOnlyList<FormSubmissionFormCounts>> CountByFormAsync(IReadOnlyCollection<string>? sites, IReadOnlyCollection<Guid>? formIds,
        DateTimeOffset now, CancellationToken ct)
    {
        if (formIds is { Count: 0 })
        {
            return [];
        }
        return await ListAsync(
            """
            SELECT site_id, form_id,
                   (array_agg(form_title ORDER BY received_at DESC, id DESC))[1],
                   coalesce(sum(CASE WHEN spam = false THEN 1 ELSE 0 END), 0),
                   coalesce(sum(CASE WHEN spam = false AND handled_at IS NULL THEN 1 ELSE 0 END), 0),
                   coalesce(sum(CASE WHEN spam = true THEN 1 ELSE 0 END), 0)
            FROM forms_submissions
            WHERE delete_at > $1
              AND ($2::text[] IS NULL OR site_id = ANY($2))
              AND ($3::uuid[] IS NULL OR form_id = ANY($3))
            GROUP BY site_id, form_id
            ORDER BY site_id, form_id
            """,
            r => new FormSubmissionFormCounts(r.GetString(0), r.GetGuid(1), r.GetString(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5)), ct,
            Sql.Time(now),
            sites is null ? Sql.NullTextArray() : Sql.TextArray(sites),
            formIds is null ? Sql.NullUuidArray() : Sql.UuidArray(formIds)).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<Guid>> MarkHandledAsync(string site, IReadOnlyCollection<Guid> formIds, IReadOnlyCollection<Guid> ids, bool handled,
        string? handledBy, DateTimeOffset at, CancellationToken ct) =>
        ids.Count == 0 || formIds.Count == 0 ? [] : await ListAsync(
            """
            WITH old AS (
                SELECT id FROM forms_submissions
                WHERE site_id = $1 AND form_id = ANY($2::uuid[]) AND id = ANY($6::uuid[]) AND delete_at > $5
                  AND (handled_at IS NULL) = $7
                ORDER BY id
                FOR UPDATE
            )
            UPDATE forms_submissions s SET handled_by = $4, handled_at = $3
            FROM old WHERE s.id = old.id
            RETURNING s.id
            """,
            r => r.GetGuid(0), ct,
            Sql.Text(site), Sql.UuidArray(formIds), Sql.Time(handled ? at : null), Sql.Text(handled ? handledBy : null), Sql.Time(at), Sql.UuidArray(ids), Sql.Bool(handled))
            .ConfigureAwait(false);

    public async ValueTask<FormSpamChanges> MarkSpamAsync(string site, IReadOnlyCollection<Guid> formIds, IReadOnlyCollection<Guid> ids, bool spam,
        DateTimeOffset now, CancellationToken ct)
    {
        if (ids.Count == 0 || formIds.Count == 0)
        {
            return FormSpamChanges.None;
        }
        if (spam)
        {
            var marked = await ListAsync(
                """
                WITH old AS (
                    SELECT id FROM forms_submissions
                    WHERE site_id = $1 AND form_id = ANY($2::uuid[]) AND id = ANY($3::uuid[]) AND delete_at > $4 AND spam = false
                    ORDER BY id
                    FOR UPDATE
                )
                UPDATE forms_submissions s SET spam = true, delete_at = LEAST(s.normal_delete_at, $5)
                FROM old WHERE s.id = old.id
                RETURNING s.id
                """,
                r => r.GetGuid(0), ct, Sql.Text(site), Sql.UuidArray(formIds), Sql.UuidArray(ids), Sql.Time(now),
                Sql.Time(now.AddDays(FormSubmissionRetention.SpamDays))).ConfigureAwait(false);
            return new FormSpamChanges(marked, []);
        }
        var cleared = await ListAsync(
            """
            WITH old AS (
                SELECT id FROM forms_submissions
                WHERE site_id = $1 AND form_id = ANY($2::uuid[]) AND id = ANY($3::uuid[]) AND delete_at > $4 AND spam = true
                ORDER BY id
                FOR UPDATE
            )
            UPDATE forms_submissions s SET spam = false, delete_at = s.normal_delete_at
            FROM old WHERE s.id = old.id
            RETURNING s.id
            """,
            r => r.GetGuid(0), ct, Sql.Text(site), Sql.UuidArray(formIds), Sql.UuidArray(ids), Sql.Time(now)).ConfigureAwait(false);
        return new FormSpamChanges(cleared, cleared);
    }

    public async ValueTask<IReadOnlyList<Guid>> DeleteAsync(string site, IReadOnlyCollection<Guid> formIds, IReadOnlyCollection<Guid> ids,
        DateTimeOffset now, CancellationToken ct) =>
        ids.Count == 0 || formIds.Count == 0 ? [] : await ListAsync(
            """
            WITH old AS (
                SELECT id FROM forms_submissions
                WHERE site_id = $1 AND form_id = ANY($2::uuid[]) AND id = ANY($3::uuid[]) AND delete_at > $4
                ORDER BY id
                FOR UPDATE
            )
            DELETE FROM forms_submissions s USING old WHERE s.id = old.id RETURNING s.id
            """,
            r => r.GetGuid(0), ct, Sql.Text(site), Sql.UuidArray(formIds), Sql.UuidArray(ids), Sql.Time(now)).ConfigureAwait(false);

    public async ValueTask<FormRecipientsRow?> GetRecipientsAsync(Guid formId, CancellationToken ct)
    {
        var rows = await ListAsync(
            "SELECT site_id, email FROM forms_recipients WHERE form_id = $1 ORDER BY position",
            r => (Site: r.GetString(0), Email: r.GetString(1)), ct, Sql.Uuid(formId)).ConfigureAwait(false);
        return rows.Count == 0 ? null : new FormRecipientsRow(formId, rows[0].Site, [.. rows.Select(r => r.Email)]);
    }

    public async ValueTask ReplaceRecipientsAsync(string site, Guid formId, IReadOnlyList<string> recipients, CancellationToken ct)
    {
        // Two saves of one form run one after the other, so each list stands whole and neither fails on the key.
        await ListAsync("SELECT pg_advisory_xact_lock(hashtext('aronia.forms.recipients:' || $1))", _ => 0, ct, Sql.Text(formId.ToString("D")))
            .ConfigureAwait(false);
        await ExecuteAsync("DELETE FROM forms_recipients WHERE form_id = $1", ct, Sql.Uuid(formId)).ConfigureAwait(false);
        for (var i = 0; i < recipients.Count; i++)
        {
            await ExecuteAsync(
                "INSERT INTO forms_recipients (form_id, site_id, position, email) VALUES ($1, $2, $3, $4)",
                ct, Sql.Uuid(formId), Sql.Text(site), Sql.Int(i), Sql.Text(recipients[i])).ConfigureAwait(false);
        }
    }

    public async ValueTask<int> DeleteRecipientsWithoutFormAsync(CancellationToken ct) =>
        await ExecuteAsync(
            "DELETE FROM forms_recipients WHERE NOT EXISTS (SELECT 1 FROM entries e WHERE e.id = form_id)",
            ct).ConfigureAwait(false);

    public async ValueTask<int> PruneAsync(DateTimeOffset now, int batch, CancellationToken ct) =>
        batch <= 0 ? 0 : await ExecuteAsync(
            """
            DELETE FROM forms_submissions WHERE id IN (
                SELECT id FROM forms_submissions WHERE delete_at <= $1 ORDER BY delete_at, id LIMIT $2
            )
            """,
            ct, Sql.Time(now), Sql.Int(batch)).ConfigureAwait(false);

    public async ValueTask<int> ClearHandledByAsync(string userId, CancellationToken ct) =>
        await ExecuteAsync("UPDATE forms_submissions SET handled_by = NULL WHERE handled_by = $1", ct, Sql.Text(userId)).ConfigureAwait(false);
}
