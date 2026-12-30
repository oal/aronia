using Microsoft.Data.Sqlite;
using Aronia.Storage;

namespace Aronia.Sqlite;

/// <summary>
/// The forms package's submissions and recipients on SQLite: the same tables and answers as
/// <c>PostgresFormsStore</c>, which a change here is a change to too. Times are UTC text of one width, so they
/// compare as text.
/// </summary>
internal sealed class SqliteFormsStore(SqliteSession session) : SqliteStoreBase(session), IFormsStore
{
    private const string Table =
        """
        CREATE TABLE IF NOT EXISTS forms_submissions (
            id TEXT NOT NULL PRIMARY KEY,
            site_id TEXT NOT NULL,
            locale TEXT NOT NULL,
            form_id TEXT NOT NULL,
            form_title TEXT NOT NULL,
            answers TEXT NOT NULL,
            received_at TEXT NOT NULL,
            delete_at TEXT NOT NULL,
            normal_delete_at TEXT NOT NULL,
            spam INTEGER NOT NULL DEFAULT 0,
            handled_by TEXT,
            handled_at TEXT,
            success_message TEXT NOT NULL,
            success_page TEXT
        ) STRICT, WITHOUT ROWID
        """;

    private const string RecipientsTable =
        """
        CREATE TABLE IF NOT EXISTS forms_recipients (
            form_id TEXT NOT NULL,
            site_id TEXT NOT NULL,
            position INTEGER NOT NULL,
            email TEXT NOT NULL,
            PRIMARY KEY (form_id, position)
        ) STRICT, WITHOUT ROWID
        """;

    private static readonly (string Name, string Sql)[] Indexes =
    [
        ("forms_submissions_form", "CREATE INDEX forms_submissions_form ON forms_submissions (site_id, form_id, received_at DESC, id DESC)"),
        ("forms_submissions_delete", "CREATE INDEX forms_submissions_delete ON forms_submissions (delete_at)"),
        ("forms_submissions_handled_by", "CREATE INDEX forms_submissions_handled_by ON forms_submissions (handled_by) WHERE handled_by IS NOT NULL"),
    ];

    private const string Columns =
        "id, site_id, locale, form_id, form_title, answers, received_at, delete_at, normal_delete_at, spam, handled_by, handled_at, success_message, success_page";

    private const string InsertColumns =
        "id, site_id, locale, form_id, form_title, answers, received_at, delete_at, normal_delete_at, spam, handled_by, handled_at, success_message, success_page";

    private static FormSubmissionRow Map(SqliteDataReader r) => new(
        r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetGuid(3), r.GetString(4),
        FormSubmissionJson.Deserialize(r.GetString(5)), r.GetTime(6), r.GetTime(7), r.GetTime(8), r.GetInt64(9) != 0,
        r.GetText(10), r.GetTimeOrNull(11), r.GetString(12), r.GetText(13));

    public async ValueTask EnsureAsync(CancellationToken ct)
    {
        await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
        Session.Write(db =>
        {
            db.Run(Table);
            db.Run(RecipientsTable);
            var there = db.List("SELECT name FROM sqlite_schema WHERE type = 'index'", r => r.GetString(0)).ToHashSet(StringComparer.Ordinal);
            foreach (var (name, sql) in Indexes)
            {
                if (there.Contains(name))
                {
                    continue;
                }
                db.Run(sql);
                Statistics.Add(db, "forms_submissions", name, Statistics.Of(name));
            }
            return true;
        });
        Session.Wrote = true;
    }

    public ValueTask<FormSubmissionRow?> GetAsync(Guid id, DateTimeOffset now, CancellationToken ct) =>
        SingleAsync($"SELECT {Columns} FROM forms_submissions WHERE id = $1 AND delete_at > $2", Map, ct, Sql.Uuid(id), Sql.Time(now));

    public async ValueTask<IReadOnlyList<FormSubmissionRow>> GetManyAsync(IReadOnlyCollection<Guid> ids, DateTimeOffset now, CancellationToken ct) =>
        ids.Count == 0 ? [] : await ListAsync($"SELECT {Columns} FROM forms_submissions WHERE id IN (SELECT value FROM json_each($1)) AND delete_at > $2 ORDER BY id",
            Map, ct, Sql.UuidArray(ids), Sql.Time(now)).ConfigureAwait(false);

    public async ValueTask<FormSubmissionRow> StoreAsync(FormSubmissionRow submission, CancellationToken ct)
    {
        // A repeat of an id still within its time leaves the row alone; one past its time is replaced. The returned row
        // is always the one stored (or the one there first), so two posts at once get the same result.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var stored = await WriteListAsync(
                $"""
                INSERT INTO forms_submissions AS s ({InsertColumns})
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14)
                ON CONFLICT (id) DO UPDATE SET
                    site_id = excluded.site_id, locale = excluded.locale, form_id = excluded.form_id, form_title = excluded.form_title,
                    answers = excluded.answers, received_at = excluded.received_at, delete_at = excluded.delete_at, normal_delete_at = excluded.normal_delete_at,
                    spam = excluded.spam, handled_by = excluded.handled_by, handled_at = excluded.handled_at, success_message = excluded.success_message,
                    success_page = excluded.success_page
                WHERE s.delete_at <= excluded.received_at
                RETURNING {Columns}
                """,
                Map, ct,
                Sql.Uuid(submission.Id), Sql.Text(submission.Site), Sql.Text(submission.Locale), Sql.Uuid(submission.FormId), Sql.Text(submission.FormTitle),
                Sql.Text(FormSubmissionJson.Serialize(submission.Answers)), Sql.Time(submission.ReceivedAt), Sql.Time(submission.DeleteAt), Sql.Time(submission.NormalDeleteAt),
                Sql.Bool(submission.Spam), Sql.Text(submission.HandledBy), Sql.Time(submission.HandledAt), Sql.Text(submission.SuccessMessage), Sql.Text(submission.SuccessPage))
                .ConfigureAwait(false);
            if (stored.Count > 0)
            {
                return stored[0];
            }
            var existing = await SingleAsync($"SELECT {Columns} FROM forms_submissions WHERE id = $1 AND delete_at > $2", Map, ct,
                Sql.Uuid(submission.Id), Sql.Time(submission.ReceivedAt)).ConfigureAwait(false);
            if (existing is not null)
            {
                return existing;
            }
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
        var conditions = "site_id = $1 AND form_id = $2 AND delete_at > $3";
        var parameters = new List<SqliteParameter> { Sql.Text(site), Sql.Uuid(formId), Sql.Time(now) };
        if (spam is { } onlySpam)
        {
            parameters.Add(Sql.Bool(onlySpam));
            conditions += $" AND spam = ${parameters.Count}";
        }
        if (handled is { } isHandled)
        {
            conditions += isHandled ? " AND handled_at IS NOT NULL" : " AND handled_at IS NULL";
        }
        if (after is { } cursor)
        {
            parameters.Add(Sql.Time(cursor.ReceivedAt));
            var at = parameters.Count;
            parameters.Add(Sql.Uuid(cursor.Id));
            conditions += $" AND (received_at < ${at} OR (received_at = ${at} AND id < ${parameters.Count}))";
        }
        parameters.Add(Sql.Int(limit));
        return await ListAsync(
            $"SELECT {Columns} FROM forms_submissions WHERE {conditions} ORDER BY received_at DESC, id DESC LIMIT ${parameters.Count}",
            Map, ct, [.. parameters]).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<FormSubmissionRow>> ListChronologicalAsync(string site, Guid formId, bool? spam,
        DateTimeOffset now, (DateTimeOffset ReceivedAt, Guid Id)? after, int limit, CancellationToken ct)
    {
        if (limit <= 0)
        {
            return [];
        }
        var conditions = "site_id = $1 AND form_id = $2 AND delete_at > $3";
        var parameters = new List<SqliteParameter> { Sql.Text(site), Sql.Uuid(formId), Sql.Time(now) };
        if (spam is { } onlySpam)
        {
            parameters.Add(Sql.Bool(onlySpam));
            conditions += $" AND spam = ${parameters.Count}";
        }
        if (after is { } cursor)
        {
            parameters.Add(Sql.Time(cursor.ReceivedAt));
            var at = parameters.Count;
            parameters.Add(Sql.Uuid(cursor.Id));
            conditions += $" AND (received_at > ${at} OR (received_at = ${at} AND id > ${parameters.Count}))";
        }
        parameters.Add(Sql.Int(limit));
        return await ListAsync(
            $"SELECT {Columns} FROM forms_submissions WHERE {conditions} ORDER BY received_at ASC, id ASC LIMIT ${parameters.Count}",
            Map, ct, [.. parameters]).ConfigureAwait(false);
    }

    public async ValueTask<FormSubmissionCounts> CountAsync(string site, IReadOnlyCollection<Guid> formIds, DateTimeOffset now, CancellationToken ct)
    {
        if (formIds.Count == 0)
        {
            return new FormSubmissionCounts(0, 0, 0);
        }
        var rows = await ListAsync(
            """
            SELECT coalesce(sum(CASE WHEN spam = 0 THEN 1 ELSE 0 END), 0),
                   coalesce(sum(CASE WHEN spam = 0 AND handled_at IS NULL THEN 1 ELSE 0 END), 0),
                   coalesce(sum(CASE WHEN spam = 1 THEN 1 ELSE 0 END), 0)
            FROM forms_submissions
            WHERE site_id = $1 AND form_id IN (SELECT value FROM json_each($2)) AND delete_at > $3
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
            SELECT s.site_id, s.form_id,
                   (SELECT t.form_title FROM forms_submissions t
                    WHERE t.site_id = s.site_id AND t.form_id = s.form_id AND t.delete_at > $1
                    ORDER BY t.received_at DESC, t.id DESC LIMIT 1),
                   coalesce(sum(CASE WHEN s.spam = 0 THEN 1 ELSE 0 END), 0),
                   coalesce(sum(CASE WHEN s.spam = 0 AND s.handled_at IS NULL THEN 1 ELSE 0 END), 0),
                   coalesce(sum(CASE WHEN s.spam = 1 THEN 1 ELSE 0 END), 0)
            FROM forms_submissions s
            WHERE s.delete_at > $1
              AND ($2 IS NULL OR s.site_id IN (SELECT value FROM json_each($2)))
              AND ($3 IS NULL OR s.form_id IN (SELECT value FROM json_each($3)))
            GROUP BY s.site_id, s.form_id
            ORDER BY s.site_id, s.form_id
            """,
            r => new FormSubmissionFormCounts(r.GetString(0), r.GetGuid(1), r.GetString(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5)), ct,
            Sql.Time(now),
            sites is null ? Sql.NullTextArray() : Sql.TextArray(sites),
            formIds is null ? Sql.NullTextArray() : Sql.UuidArray(formIds)).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<Guid>> MarkHandledAsync(string site, IReadOnlyCollection<Guid> formIds, IReadOnlyCollection<Guid> ids, bool handled,
        string? handledBy, DateTimeOffset at, CancellationToken ct) =>
        ids.Count == 0 || formIds.Count == 0 ? [] : await WriteListAsync(
            """
            UPDATE forms_submissions SET handled_by = $4, handled_at = $3
            WHERE site_id = $1 AND form_id IN (SELECT value FROM json_each($2)) AND id IN (SELECT value FROM json_each($6)) AND delete_at > $5
              AND (handled_at IS NULL) = $7
            RETURNING id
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
        await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
        return Session.Write(db =>
        {
            var old = db.List(
                $"""
                SELECT id, delete_at, normal_delete_at FROM forms_submissions
                WHERE site_id = $1 AND form_id IN (SELECT value FROM json_each($2)) AND id IN (SELECT value FROM json_each($3))
                  AND delete_at > $4 AND spam = {(spam ? 0 : 1)}
                ORDER BY id
                """,
                r => (Id: r.GetGuid(0), DeleteAt: r.GetTime(1), NormalDeleteAt: r.GetTime(2)),
                Sql.Text(site), Sql.UuidArray(formIds), Sql.UuidArray(ids), Sql.Time(now));
            var spamLimit = now.AddDays(FormSubmissionRetention.SpamDays);
            foreach (var row in old)
            {
                var deleteAt = spam ? (row.NormalDeleteAt < spamLimit ? row.NormalDeleteAt : spamLimit) : row.NormalDeleteAt;
                db.Execute("UPDATE forms_submissions SET spam = $1, delete_at = $2 WHERE id = $3",
                    Sql.Bool(spam), Sql.Time(deleteAt), Sql.Uuid(row.Id));
            }
            if (old.Count > 0)
            {
                Session.Wrote = true;
            }
            var changed = old.Select(r => r.Id).ToList();
            return new FormSpamChanges(changed, spam ? [] : changed);
        });
    }

    public async ValueTask<IReadOnlyList<Guid>> DeleteAsync(string site, IReadOnlyCollection<Guid> formIds, IReadOnlyCollection<Guid> ids,
        DateTimeOffset now, CancellationToken ct) =>
        ids.Count == 0 || formIds.Count == 0 ? [] : await WriteListAsync(
            """
            DELETE FROM forms_submissions
            WHERE site_id = $1 AND form_id IN (SELECT value FROM json_each($2)) AND id IN (SELECT value FROM json_each($3)) AND delete_at > $4
            RETURNING id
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
            "DELETE FROM forms_recipients WHERE form_id NOT IN (SELECT id FROM entries)",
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
