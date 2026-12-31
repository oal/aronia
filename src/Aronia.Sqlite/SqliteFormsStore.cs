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
            summary TEXT NOT NULL,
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

    private const string EmailsTable =
        """
        CREATE TABLE IF NOT EXISTS forms_submission_emails (
            submission_id TEXT NOT NULL PRIMARY KEY,
            sent_hashes TEXT NOT NULL DEFAULT '',
            failure_reason TEXT,
            failure_recipients INTEGER,
            suppressed INTEGER NOT NULL DEFAULT 0,
            passed_on INTEGER NOT NULL DEFAULT 0,
            reply_to_key TEXT,
            done INTEGER NOT NULL DEFAULT 0
        ) STRICT, WITHOUT ROWID
        """;

    private static readonly (string Name, string Sql)[] Indexes =
    [
        ("forms_submissions_form", "CREATE INDEX forms_submissions_form ON forms_submissions (site_id, form_id, received_at DESC, id DESC)"),
        ("forms_submissions_delete", "CREATE INDEX forms_submissions_delete ON forms_submissions (delete_at)"),
        ("forms_submissions_handled_by", "CREATE INDEX forms_submissions_handled_by ON forms_submissions (handled_by) WHERE handled_by IS NOT NULL"),
    ];

    private const string Columns =
        "id, site_id, locale, form_id, form_title, answers, summary, received_at, delete_at, normal_delete_at, spam, handled_by, handled_at, success_message, success_page";

    private const string LightColumns =
        "id, site_id, locale, form_id, form_title, summary, received_at, delete_at, normal_delete_at, spam, handled_by, handled_at, success_message, success_page";

    private const string InsertColumns =
        "id, site_id, locale, form_id, form_title, answers, summary, received_at, delete_at, normal_delete_at, spam, handled_by, handled_at, success_message, success_page";

    private static FormSubmissionRow Map(SqliteDataReader r) => new(
        r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetGuid(3), r.GetString(4),
        FormSubmissionJson.Deserialize(r.GetString(5)), r.GetTime(7), r.GetTime(8), r.GetTime(9), r.GetInt64(10) != 0,
        r.GetText(11), r.GetTimeOrNull(12), r.GetString(13), r.GetText(14))
    {
        Summary = FormSubmissionJson.DeserializeSummary(r.GetString(6)),
    };

    private static FormSubmissionRow MapLight(SqliteDataReader r) => new(
        r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetGuid(3), r.GetString(4),
        [], r.GetTime(6), r.GetTime(7), r.GetTime(8), r.GetInt64(9) != 0,
        r.GetText(10), r.GetTimeOrNull(11), r.GetString(12), r.GetText(13))
    {
        Summary = FormSubmissionJson.DeserializeSummary(r.GetString(5)),
    };

    public async ValueTask EnsureAsync(CancellationToken ct)
    {
        await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
        Session.Write(db =>
        {
            db.Run(Table);
            db.Run(RecipientsTable);
            db.Run(EmailsTable);
            var columns = db.List("PRAGMA table_info(forms_submission_emails)", r => r.GetString(1));
            if (!columns.Contains("reply_to_key", StringComparer.Ordinal))
            {
                db.Run("ALTER TABLE forms_submission_emails ADD COLUMN reply_to_key TEXT");
            }
            if (!columns.Contains("done", StringComparer.Ordinal))
            {
                db.Run("ALTER TABLE forms_submission_emails ADD COLUMN done INTEGER NOT NULL DEFAULT 0");
            }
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
        ids.Count == 0 ? [] : await ListAsync($"SELECT {LightColumns} FROM forms_submissions WHERE id IN (SELECT value FROM json_each($1)) AND delete_at > $2 ORDER BY id",
            MapLight, ct, Sql.UuidArray(ids), Sql.Time(now)).ConfigureAwait(false);

    public async ValueTask<FormSubmissionRow> StoreAsync(FormSubmissionRow submission, CancellationToken ct) =>
        (await StoreOnceAsync(submission, ct).ConfigureAwait(false)).Submission;

    public async ValueTask<FormSubmissionStoreResult> StoreOnceAsync(FormSubmissionRow submission, CancellationToken ct)
    {
        // A repeat of an id still within its time leaves the row alone; one past its time is replaced. The returned row
        // is always the one stored (or the one there first), so two posts at once get the same result, and only the
        // call that stored it gets IsNew.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var inserted = await WriteListAsync(
                $"""
                INSERT INTO forms_submissions ({InsertColumns})
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15)
                ON CONFLICT (id) DO NOTHING
                RETURNING {Columns}
                """,
                Map, ct, ParametersOf(submission)).ConfigureAwait(false);
            if (inserted.Count > 0)
            {
                return new FormSubmissionStoreResult(inserted[0], true);
            }
            var replaced = await WriteListAsync(
                $"""
                UPDATE forms_submissions SET
                    site_id = $2, locale = $3, form_id = $4, form_title = $5,
                    answers = $6, summary = $7, received_at = $8, delete_at = $9, normal_delete_at = $10,
                    spam = $11, handled_by = $12, handled_at = $13, success_message = $14, success_page = $15
                WHERE id = $1 AND delete_at <= $16
                RETURNING {Columns}
                """,
                Map, ct, ParametersOf(submission).Append(Sql.Time(submission.ReceivedAt)).ToArray()).ConfigureAwait(false);
            if (replaced.Count > 0)
            {
                await ExecuteAsync("DELETE FROM forms_submission_emails WHERE submission_id = $1", ct, Sql.Uuid(submission.Id)).ConfigureAwait(false);
                return new FormSubmissionStoreResult(replaced[0], true);
            }
            var existing = await SingleAsync($"SELECT {Columns} FROM forms_submissions WHERE id = $1 AND delete_at > $2", Map, ct,
                Sql.Uuid(submission.Id), Sql.Time(submission.ReceivedAt)).ConfigureAwait(false);
            if (existing is not null)
            {
                return new FormSubmissionStoreResult(existing, false);
            }
        }
        throw new InvalidOperationException("A form submission with this id could not be stored or read.");
    }

    private static SqliteParameter[] ParametersOf(FormSubmissionRow submission) =>
    [
        Sql.Uuid(submission.Id), Sql.Text(submission.Site), Sql.Text(submission.Locale), Sql.Uuid(submission.FormId), Sql.Text(submission.FormTitle),
        Sql.Text(FormSubmissionJson.Serialize(submission.Answers)), Sql.Text(FormSubmissionJson.SerializeSummary(submission.Summary)),
        Sql.Time(submission.ReceivedAt), Sql.Time(submission.DeleteAt), Sql.Time(submission.NormalDeleteAt),
        Sql.Bool(submission.Spam), Sql.Text(submission.HandledBy), Sql.Time(submission.HandledAt), Sql.Text(submission.SuccessMessage), Sql.Text(submission.SuccessPage),
    ];

    public async ValueTask<FormEmailState?> GetEmailStateAsync(Guid submissionId, CancellationToken ct) =>
        await SingleAsync(
            "SELECT passed_on, suppressed, reply_to_key, sent_hashes, failure_reason, failure_recipients, done FROM forms_submission_emails WHERE submission_id = $1",
            r => new FormEmailState(r.GetInt64(0) != 0, r.GetInt64(1) != 0, r.GetText(2),
                r.GetString(3).Length == 0 ? [] : r.GetString(3).Split(',', StringSplitOptions.RemoveEmptyEntries),
                r.GetText(4), r.IsDBNull(5) ? null : (int)r.GetInt64(5), r.GetInt64(6) != 0),
            ct, Sql.Uuid(submissionId)).ConfigureAwait(false);

    public async ValueTask<bool> TryClaimPassOnAsync(Guid submissionId, CancellationToken ct) =>
        (await WriteListAsync(
            """
            INSERT INTO forms_submission_emails (submission_id, passed_on) VALUES ($1, 1)
            ON CONFLICT (submission_id) DO UPDATE SET passed_on = 1
            WHERE forms_submission_emails.passed_on = 0 AND forms_submission_emails.suppressed = 0
            RETURNING submission_id
            """, r => r.GetGuid(0), ct, Sql.Uuid(submissionId)).ConfigureAwait(false)).Count == 1;

    public async ValueTask SuppressPassOnAsync(Guid submissionId, CancellationToken ct) =>
        await ExecuteAsync(
            """
            INSERT INTO forms_submission_emails (submission_id, suppressed) VALUES ($1, 1)
            ON CONFLICT (submission_id) DO UPDATE SET suppressed = 1
            WHERE forms_submission_emails.passed_on = 0
            """, ct, Sql.Uuid(submissionId)).ConfigureAwait(false);

    public async ValueTask SetReplyToKeyAsync(Guid submissionId, string? replyToKey, CancellationToken ct) =>
        await ExecuteAsync(
            """
            INSERT INTO forms_submission_emails (submission_id, reply_to_key)
            SELECT $1, $2 WHERE EXISTS (SELECT 1 FROM forms_submissions WHERE id = $1)
            ON CONFLICT (submission_id) DO UPDATE SET reply_to_key = coalesce(forms_submission_emails.reply_to_key, excluded.reply_to_key)
            """, ct, Sql.Uuid(submissionId), Sql.Text(replyToKey)).ConfigureAwait(false);

    public async ValueTask RecordEmailSentAsync(Guid submissionId, string recipientHash, CancellationToken ct) =>
        await ExecuteAsync(
            """
            INSERT INTO forms_submission_emails (submission_id, sent_hashes)
            SELECT $1, $2 WHERE EXISTS (SELECT 1 FROM forms_submissions WHERE id = $1)
            ON CONFLICT (submission_id) DO UPDATE SET
                sent_hashes = CASE
                    WHEN forms_submission_emails.sent_hashes = '' THEN $2
                    WHEN instr(',' || forms_submission_emails.sent_hashes || ',', ',' || $2 || ',') > 0 THEN forms_submission_emails.sent_hashes
                    ELSE forms_submission_emails.sent_hashes || ',' || $2 END,
                failure_reason = NULL,
                failure_recipients = NULL
            """, ct, Sql.Uuid(submissionId), Sql.Text(recipientHash)).ConfigureAwait(false);

    public async ValueTask FinishEmailAsync(Guid submissionId, CancellationToken ct) =>
        await ExecuteAsync(
            "UPDATE forms_submission_emails SET sent_hashes = '', failure_reason = NULL, failure_recipients = NULL, done = 1 WHERE submission_id = $1",
            ct, Sql.Uuid(submissionId)).ConfigureAwait(false);

    public async ValueTask RecordEmailFailureAsync(Guid submissionId, string reason, int recipients, CancellationToken ct) =>
        await ExecuteAsync(
            """
            INSERT INTO forms_submission_emails (submission_id, failure_reason, failure_recipients)
            SELECT $1, $2, $3 WHERE EXISTS (SELECT 1 FROM forms_submissions WHERE id = $1)
            ON CONFLICT (submission_id) DO UPDATE SET failure_reason = $2, failure_recipients = $3
            """, ct, Sql.Uuid(submissionId), Sql.Text(reason), Sql.Int(recipients)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyDictionary<Guid, FormEmailFailure>> GetEmailFailuresAsync(IReadOnlyCollection<Guid> submissionIds,
        CancellationToken ct) =>
        submissionIds.Count == 0
            ? new Dictionary<Guid, FormEmailFailure>()
            : (await ListAsync(
                "SELECT submission_id, failure_reason, failure_recipients FROM forms_submission_emails WHERE submission_id IN (SELECT value FROM json_each($1)) AND failure_reason IS NOT NULL",
                r => (Id: r.GetGuid(0), Failure: new FormEmailFailure(r.GetString(1), r.IsDBNull(2) ? null : (int)r.GetInt64(2))), ct,
                Sql.UuidArray(submissionIds)).ConfigureAwait(false)).ToDictionary(r => r.Id, r => r.Failure);

    public async ValueTask<IReadOnlyList<Guid>> FormsWithRecipientsAsync(CancellationToken ct) =>
        await ListAsync("SELECT DISTINCT form_id FROM forms_recipients", r => r.GetGuid(0), ct).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<FormSubmissionRow>> ListAsync(string site, Guid formId, bool? spam, bool? handled,
        DateTimeOffset now, FormSubmissionPosition? after, FormSubmissionPosition? until, int limit, FormSubmissionOrder order,
        bool includeAnswers, CancellationToken ct)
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
            conditions += order == FormSubmissionOrder.OldestFirst
                ? $" AND (received_at > ${at} OR (received_at = ${at} AND id > ${parameters.Count}))"
                : $" AND (received_at < ${at} OR (received_at = ${at} AND id < ${parameters.Count}))";
        }
        if (until is { } upper)
        {
            parameters.Add(Sql.Time(upper.ReceivedAt));
            var at = parameters.Count;
            parameters.Add(Sql.Uuid(upper.Id));
            conditions += $" AND (received_at < ${at} OR (received_at = ${at} AND id <= ${parameters.Count}))";
        }
        parameters.Add(Sql.Int(limit));
        var direction = order == FormSubmissionOrder.OldestFirst ? "ASC" : "DESC";
        Func<SqliteDataReader, FormSubmissionRow> map = includeAnswers ? Map : MapLight;
        return await ListAsync(
            $"SELECT {(includeAnswers ? Columns : LightColumns)} FROM forms_submissions WHERE {conditions} ORDER BY received_at {direction}, id {direction} LIMIT ${parameters.Count}",
            map, ct, [.. parameters]).ConfigureAwait(false);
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

    public async ValueTask<IReadOnlyList<Guid>> MarkHandledAsync(string site, Guid formId, IReadOnlyCollection<Guid> ids, bool handled,
        string? handledBy, DateTimeOffset at, CancellationToken ct) =>
        ids.Count == 0 ? [] : await WriteListAsync(
            """
            UPDATE forms_submissions SET handled_by = $4, handled_at = $3
            WHERE +site_id = $1 AND +form_id = $2 AND id IN (SELECT value FROM json_each($6)) AND delete_at > $5
              AND (handled_at IS NULL) = $7
            RETURNING id
            """,
            r => r.GetGuid(0), ct,
            Sql.Text(site), Sql.Uuid(formId), Sql.Time(handled ? at : null), Sql.Text(handled ? handledBy : null), Sql.Time(at), Sql.UuidArray(ids), Sql.Bool(handled))
            .ConfigureAwait(false);

    public async ValueTask<FormSpamChanges> MarkSpamAsync(string site, Guid formId, IReadOnlyCollection<Guid> ids, bool spam,
        DateTimeOffset now, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return FormSpamChanges.None;
        }
        await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
        return Session.Write(db =>
        {
            var old = db.List(
                spam
                    ? """
                      SELECT id, normal_delete_at FROM forms_submissions
                      WHERE +site_id = $1 AND +form_id = $2 AND id IN (SELECT value FROM json_each($3))
                        AND delete_at > $4 AND spam = 0
                      ORDER BY id
                      """
                    : """
                      SELECT id, normal_delete_at FROM forms_submissions
                      WHERE +site_id = $1 AND +form_id = $2 AND id IN (SELECT value FROM json_each($3))
                        AND delete_at > $4 AND spam = 1
                      ORDER BY id
                      """,
                r => (Id: r.GetGuid(0), NormalDeleteAt: r.GetTime(1)),
                Sql.Text(site), Sql.Uuid(formId), Sql.UuidArray(ids), Sql.Time(now));
            var spamLimit = now.AddDays(FormSubmissionRetention.SpamDays);
            var changed = new List<Guid>(old.Count);
            foreach (var row in old)
            {
                var deleteAt = spam ? (row.NormalDeleteAt < spamLimit ? row.NormalDeleteAt : spamLimit) : row.NormalDeleteAt;
                db.Execute("UPDATE forms_submissions SET spam = $1, delete_at = $2 WHERE id = $3",
                    Sql.Bool(spam), Sql.Time(deleteAt), Sql.Uuid(row.Id));
                changed.Add(row.Id);
            }
            if (old.Count > 0)
            {
                Session.Wrote = true;
            }
            return new FormSpamChanges(changed, spam ? [] : changed);
        });
    }

    public async ValueTask<IReadOnlyList<Guid>> DeleteAsync(string site, Guid formId, IReadOnlyCollection<Guid> ids,
        DateTimeOffset now, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return [];
        }
        var removed = await WriteListAsync(
            """
            DELETE FROM forms_submissions
            WHERE +site_id = $1 AND +form_id = $2 AND id IN (SELECT value FROM json_each($3)) AND delete_at > $4
            RETURNING id
            """,
            r => r.GetGuid(0), ct, Sql.Text(site), Sql.Uuid(formId), Sql.UuidArray(ids), Sql.Time(now)).ConfigureAwait(false);
        if (removed.Count > 0)
        {
            await ExecuteAsync("DELETE FROM forms_submission_emails WHERE submission_id IN (SELECT value FROM json_each($1))", ct,
                Sql.UuidArray(removed)).ConfigureAwait(false);
        }
        return removed;
    }

    public async ValueTask<FormRecipientsRow?> GetRecipientsAsync(Guid formId, CancellationToken ct)
    {
        var rows = await ListAsync(
            "SELECT site_id, email FROM forms_recipients WHERE form_id = $1 ORDER BY position",
            r => (Site: r.GetString(0), Email: r.GetString(1)), ct, Sql.Uuid(formId)).ConfigureAwait(false);
        return rows.Count == 0 ? null : new FormRecipientsRow(formId, rows[0].Site, [.. rows.Select(r => r.Email)]);
    }

    public async ValueTask<bool> ReplaceRecipientsAsync(string site, Guid formId, IReadOnlyList<string> recipients, IReadOnlyList<string>? expected, CancellationToken ct)
    {
        await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
        return Session.Write(db =>
        {
            if (expected is not null)
            {
                var current = db.List("SELECT email FROM forms_recipients WHERE form_id = $1 ORDER BY position",
                    r => r.GetString(0), Sql.Uuid(formId));
                if (!FormRecipientLists.Same(current, expected))
                {
                    return false;
                }
            }
            db.Execute("DELETE FROM forms_recipients WHERE form_id = $1", Sql.Uuid(formId));
            for (var i = 0; i < recipients.Count; i++)
            {
                db.Execute(
                    "INSERT INTO forms_recipients (form_id, site_id, position, email) VALUES ($1, $2, $3, $4)",
                    Sql.Uuid(formId), Sql.Text(site), Sql.Int(i), Sql.Text(recipients[i]));
            }
            Session.Wrote = true;
            return true;
        });
    }

    public async ValueTask<int> DeleteRecipientsWithoutFormAsync(CancellationToken ct) =>
        await ExecuteAsync(
            "DELETE FROM forms_recipients WHERE form_id NOT IN (SELECT id FROM entries)",
            ct).ConfigureAwait(false);

    // Times are UTC text of one width, so they compare as text. The newest deletion comes from events_entry
    // (entry_id, position); no such event left counts as deleted long ago.
    public async ValueTask<IReadOnlyList<Guid>> ListPrunableRecipientFormsAsync(DateTimeOffset deletedBefore, int limit, CancellationToken ct)
    {
        if (limit <= 0)
        {
            return [];
        }
        return await ListAsync(
            """
            SELECT e.id FROM entries e
            WHERE e.lifecycle = 'deleted'
              AND EXISTS (SELECT 1 FROM forms_recipients r WHERE r.form_id = e.id)
              AND NOT EXISTS (SELECT 1 FROM forms_submissions s WHERE s.form_id = e.id)
              AND COALESCE((SELECT ev.at FROM events ev INDEXED BY events_entry
                             WHERE ev.entry_id = e.id AND ev.type = 'entry.deleted'
                             ORDER BY ev.position DESC LIMIT 1), '') < $1
            ORDER BY e.id
            LIMIT $2
            """,
            r => r.GetGuid(0), ct, Sql.Time(deletedBefore), Sql.Int(limit)).ConfigureAwait(false);
    }

    public async ValueTask<int> DeletePrunableRecipientsAsync(IReadOnlyList<Guid> formIds, DateTimeOffset deletedBefore, CancellationToken ct) =>
        formIds.Count == 0
            ? 0
            : await ExecuteAsync(
                """
                DELETE FROM forms_recipients
                WHERE form_id IN (SELECT value FROM json_each($1))
                  AND EXISTS (
                      SELECT 1 FROM entries e
                      WHERE e.id = forms_recipients.form_id
                        AND e.lifecycle = 'deleted'
                        AND NOT EXISTS (SELECT 1 FROM forms_submissions s WHERE s.form_id = e.id)
                        AND COALESCE((SELECT ev.at FROM events ev INDEXED BY events_entry
                                       WHERE ev.entry_id = e.id AND ev.type = 'entry.deleted'
                                       ORDER BY ev.position DESC LIMIT 1), '') < $2)
                """,
                ct, Sql.UuidArray(formIds), Sql.Time(deletedBefore)).ConfigureAwait(false);

    public async ValueTask<int> PruneAsync(DateTimeOffset now, int batch, CancellationToken ct)
    {
        if (batch <= 0)
        {
            return 0;
        }
        var removed = await WriteListAsync(
            """
            DELETE FROM forms_submissions WHERE id IN (
                SELECT id FROM forms_submissions WHERE delete_at <= $1 ORDER BY delete_at, id LIMIT $2
            )
            RETURNING id
            """,
            r => r.GetGuid(0), ct, Sql.Time(now), Sql.Int(batch)).ConfigureAwait(false);
        if (removed.Count > 0)
        {
            await ExecuteAsync("DELETE FROM forms_submission_emails WHERE submission_id IN (SELECT value FROM json_each($1))", ct,
                Sql.UuidArray(removed)).ConfigureAwait(false);
        }
        return removed.Count;
    }

    public async ValueTask<int> ClearHandledByAsync(string userId, CancellationToken ct) =>
        await ExecuteAsync("UPDATE forms_submissions SET handled_by = NULL WHERE handled_by = $1", ct, Sql.Text(userId)).ConfigureAwait(false);
}
