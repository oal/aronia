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
        "id, site_id, locale, form_id, form_title, answers::text, summary::text, received_at, delete_at, normal_delete_at, spam, handled_by, handled_at, success_message, success_page";

    private const string LightColumns =
        "id, site_id, locale, form_id, form_title, summary::text, received_at, delete_at, normal_delete_at, spam, handled_by, handled_at, success_message, success_page";

    private const string InsertColumns =
        "id, site_id, locale, form_id, form_title, answers, summary, received_at, delete_at, normal_delete_at, spam, handled_by, handled_at, success_message, success_page";

    private static FormSubmissionRow Map(NpgsqlDataReader r) => new(
        r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetGuid(3), r.GetString(4),
        FormSubmissionJson.Deserialize(r.GetString(5)), r.GetTime(7), r.GetTime(8), r.GetTime(9), r.GetBoolean(10),
        r.GetText(11), r.GetTimeOrNull(12), r.GetString(13), r.GetText(14))
    {
        Summary = FormSubmissionJson.DeserializeSummary(r.GetString(6)),
    };

    private static FormSubmissionRow MapLight(NpgsqlDataReader r) => new(
        r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetGuid(3), r.GetString(4),
        [], r.GetTime(6), r.GetTime(7), r.GetTime(8), r.GetBoolean(9),
        r.GetText(10), r.GetTimeOrNull(11), r.GetString(12), r.GetText(13))
    {
        Summary = FormSubmissionJson.DeserializeSummary(r.GetString(5)),
    };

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
                summary jsonb NOT NULL,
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
            );
            CREATE TABLE IF NOT EXISTS forms_submission_emails (
                submission_id uuid PRIMARY KEY,
                sent_hashes text NOT NULL DEFAULT '',
                failure_reason text,
                failure_recipients integer,
                suppressed boolean NOT NULL DEFAULT false,
                passed_on boolean NOT NULL DEFAULT false,
                reply_to_key text,
                done boolean NOT NULL DEFAULT false
            );
            ALTER TABLE forms_submission_emails ADD COLUMN IF NOT EXISTS reply_to_key text;
            ALTER TABLE forms_submission_emails ADD COLUMN IF NOT EXISTS done boolean NOT NULL DEFAULT false
            """, ct).ConfigureAwait(false);

    public ValueTask<FormSubmissionRow?> GetAsync(Guid id, DateTimeOffset now, CancellationToken ct) =>
        SingleAsync($"SELECT {Columns} FROM forms_submissions WHERE id = $1 AND delete_at > $2", Map, ct, Sql.Uuid(id), Sql.Time(now));

    public async ValueTask<IReadOnlyList<FormSubmissionRow>> GetManyAsync(IReadOnlyCollection<Guid> ids, DateTimeOffset now, CancellationToken ct) =>
        ids.Count == 0 ? [] : await ListAsync($"SELECT {LightColumns} FROM forms_submissions WHERE id = ANY($1::uuid[]) AND delete_at > $2 ORDER BY id",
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
            var inserted = await SingleAsync(
                $"""
                INSERT INTO forms_submissions ({InsertColumns})
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15)
                ON CONFLICT (id) DO NOTHING
                RETURNING {Columns}
                """,
                Map, ct, ParametersOf(submission)).ConfigureAwait(false);
            if (inserted is not null)
            {
                return new FormSubmissionStoreResult(inserted, true);
            }
            var replaced = await SingleAsync(
                $"""
                UPDATE forms_submissions SET
                    site_id = $2, locale = $3, form_id = $4, form_title = $5,
                    answers = $6, summary = $7, received_at = $8, delete_at = $9, normal_delete_at = $10,
                    spam = $11, handled_by = $12, handled_at = $13, success_message = $14, success_page = $15
                WHERE id = $1 AND delete_at <= $16
                RETURNING {Columns}
                """,
                Map, ct, ParametersOf(submission).Append(Sql.Time(submission.ReceivedAt)).ToArray()).ConfigureAwait(false);
            if (replaced is not null)
            {
                await ExecuteAsync("DELETE FROM forms_submission_emails WHERE submission_id = $1", ct, Sql.Uuid(submission.Id)).ConfigureAwait(false);
                return new FormSubmissionStoreResult(replaced, true);
            }
            var existing = await SingleAsync($"SELECT {Columns} FROM forms_submissions WHERE id = $1 AND delete_at > $2", Map, ct,
                Sql.Uuid(submission.Id), Sql.Time(submission.ReceivedAt)).ConfigureAwait(false);
            if (existing is not null)
            {
                return new FormSubmissionStoreResult(existing, false);
            }
            // The earlier row went away between the conflict and the read: try the insert again.
        }
        throw new InvalidOperationException("A form submission with this id could not be stored or read.");
    }

    private static NpgsqlParameter[] ParametersOf(FormSubmissionRow submission) =>
    [
        Sql.Uuid(submission.Id), Sql.Text(submission.Site), Sql.Text(submission.Locale), Sql.Uuid(submission.FormId), Sql.Text(submission.FormTitle),
        Sql.Jsonb(FormSubmissionJson.Serialize(submission.Answers)), Sql.Jsonb(FormSubmissionJson.SerializeSummary(submission.Summary)),
        Sql.Time(submission.ReceivedAt), Sql.Time(submission.DeleteAt), Sql.Time(submission.NormalDeleteAt),
        Sql.Bool(submission.Spam), Sql.Text(submission.HandledBy), Sql.Time(submission.HandledAt), Sql.Text(submission.SuccessMessage), Sql.Text(submission.SuccessPage),
    ];

    public async ValueTask<FormEmailState?> GetEmailStateAsync(Guid submissionId, CancellationToken ct) =>
        await SingleAsync(
            "SELECT passed_on, suppressed, reply_to_key, sent_hashes, failure_reason, failure_recipients, done FROM forms_submission_emails WHERE submission_id = $1",
            r => new FormEmailState(r.GetBoolean(0), r.GetBoolean(1), r.GetText(2),
                r.GetString(3).Length == 0 ? [] : r.GetString(3).Split(',', StringSplitOptions.RemoveEmptyEntries),
                r.GetText(4), r.IsDBNull(5) ? null : r.GetInt32(5), r.GetBoolean(6)),
            ct, Sql.Uuid(submissionId)).ConfigureAwait(false);

    public async ValueTask<bool> TryClaimPassOnAsync(Guid submissionId, CancellationToken ct) =>
        (await ListAsync(
            """
            INSERT INTO forms_submission_emails (submission_id, passed_on) VALUES ($1, true)
            ON CONFLICT (submission_id) DO UPDATE SET passed_on = true
            WHERE forms_submission_emails.passed_on = false AND forms_submission_emails.suppressed = false
            RETURNING submission_id
            """, r => r.GetGuid(0), ct, Sql.Uuid(submissionId)).ConfigureAwait(false)).Count == 1;

    public async ValueTask SuppressPassOnAsync(Guid submissionId, CancellationToken ct) =>
        await ExecuteAsync(
            """
            INSERT INTO forms_submission_emails (submission_id, suppressed) VALUES ($1, true)
            ON CONFLICT (submission_id) DO UPDATE SET suppressed = true
            WHERE forms_submission_emails.passed_on = false
            """, ct, Sql.Uuid(submissionId)).ConfigureAwait(false);

    public async ValueTask SetReplyToKeyAsync(Guid submissionId, string? replyToKey, CancellationToken ct) =>
        await ExecuteAsync(
            """
            INSERT INTO forms_submission_emails (submission_id, reply_to_key)
            SELECT id, $2::text FROM (SELECT id FROM forms_submissions WHERE id = $1 FOR KEY SHARE) s
            ON CONFLICT (submission_id) DO UPDATE SET reply_to_key = coalesce(forms_submission_emails.reply_to_key, EXCLUDED.reply_to_key)
            """, ct, Sql.Uuid(submissionId), Sql.Text(replyToKey)).ConfigureAwait(false);

    public async ValueTask RecordEmailSentAsync(Guid submissionId, string recipientHash, CancellationToken ct) =>
        await ExecuteAsync(
            """
            INSERT INTO forms_submission_emails (submission_id, sent_hashes)
            SELECT id, $2::text FROM (SELECT id FROM forms_submissions WHERE id = $1 FOR KEY SHARE) s
            ON CONFLICT (submission_id) DO UPDATE SET
                sent_hashes = CASE
                    WHEN forms_submission_emails.sent_hashes = '' THEN $2
                    WHEN (',' || forms_submission_emails.sent_hashes || ',') LIKE ('%,' || $2 || ',%') THEN forms_submission_emails.sent_hashes
                    ELSE forms_submission_emails.sent_hashes || ',' || $2 END,
                failure_reason = NULL,
                failure_recipients = NULL
            """, ct, Sql.Uuid(submissionId), Sql.Text(recipientHash)).ConfigureAwait(false);

    public async ValueTask FinishEmailAsync(Guid submissionId, CancellationToken ct) =>
        await ExecuteAsync(
            "UPDATE forms_submission_emails SET sent_hashes = '', failure_reason = NULL, failure_recipients = NULL, done = true WHERE submission_id = $1",
            ct, Sql.Uuid(submissionId)).ConfigureAwait(false);

    public async ValueTask RecordEmailFailureAsync(Guid submissionId, string reason, int recipients, CancellationToken ct) =>
        await ExecuteAsync(
            """
            INSERT INTO forms_submission_emails (submission_id, failure_reason, failure_recipients)
            SELECT id, $2::text, $3::integer FROM (SELECT id FROM forms_submissions WHERE id = $1 FOR KEY SHARE) s
            ON CONFLICT (submission_id) DO UPDATE SET failure_reason = $2, failure_recipients = $3
            """, ct, Sql.Uuid(submissionId), Sql.Text(reason), Sql.Int(recipients)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyDictionary<Guid, FormEmailFailure>> GetEmailFailuresAsync(IReadOnlyCollection<Guid> submissionIds,
        CancellationToken ct) =>
        submissionIds.Count == 0
            ? new Dictionary<Guid, FormEmailFailure>()
            : (await ListAsync(
                "SELECT submission_id, failure_reason, failure_recipients FROM forms_submission_emails WHERE submission_id = ANY($1::uuid[]) AND failure_reason IS NOT NULL",
                r => (Id: r.GetGuid(0), Failure: new FormEmailFailure(r.GetString(1), r.IsDBNull(2) ? null : r.GetInt32(2))), ct,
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
        var sql = new StringBuilder($"SELECT {(includeAnswers ? Columns : LightColumns)} FROM forms_submissions WHERE site_id = $1 AND form_id = $2 AND delete_at > $3");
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
            sql.Append($" AND (received_at, id) {(order == FormSubmissionOrder.OldestFirst ? ">" : "<")} (${at}, ${parameters.Count})");
        }
        if (until is { } upper)
        {
            parameters.Add(Sql.Time(upper.ReceivedAt));
            var at = parameters.Count;
            parameters.Add(Sql.Uuid(upper.Id));
            sql.Append($" AND (received_at, id) <= (${at}, ${parameters.Count})");
        }
        parameters.Add(Sql.Int(limit));
        var direction = order == FormSubmissionOrder.OldestFirst ? "ASC" : "DESC";
        sql.Append($" ORDER BY received_at {direction}, id {direction} LIMIT ${parameters.Count}");
        Func<NpgsqlDataReader, FormSubmissionRow> map = includeAnswers ? Map : MapLight;
        return await ListAsync(sql.ToString(), map, ct, [.. parameters]).ConfigureAwait(false);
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

    public async ValueTask<IReadOnlyList<Guid>> MarkHandledAsync(string site, Guid formId, IReadOnlyCollection<Guid> ids, bool handled,
        string? handledBy, DateTimeOffset at, CancellationToken ct) =>
        ids.Count == 0 ? [] : await ListAsync(
            """
            WITH old AS (
                SELECT id FROM forms_submissions
                WHERE site_id = $1 AND form_id = $2 AND id = ANY($6::uuid[]) AND delete_at > $5
                  AND (handled_at IS NULL) = $7
                ORDER BY id
                FOR UPDATE
            )
            UPDATE forms_submissions s SET handled_by = $4, handled_at = $3
            FROM old WHERE s.id = old.id
            RETURNING s.id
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
        if (spam)
        {
            var marked = await ListAsync(
                """
                WITH old AS (
                    SELECT id FROM forms_submissions
                    WHERE site_id = $1 AND form_id = $2 AND id = ANY($3::uuid[]) AND delete_at > $4 AND spam = false
                    ORDER BY id
                    FOR UPDATE
                )
                UPDATE forms_submissions s SET spam = true, delete_at = LEAST(s.normal_delete_at, $5)
                FROM old WHERE s.id = old.id
                RETURNING s.id
                """,
                r => r.GetGuid(0), ct, Sql.Text(site), Sql.Uuid(formId), Sql.UuidArray(ids), Sql.Time(now),
                Sql.Time(now.AddDays(FormSubmissionRetention.SpamDays))).ConfigureAwait(false);
            return new FormSpamChanges(marked, []);
        }
        var cleared = await ListAsync(
            """
            WITH old AS (
                SELECT id FROM forms_submissions
                WHERE site_id = $1 AND form_id = $2 AND id = ANY($3::uuid[]) AND delete_at > $4 AND spam = true
                ORDER BY id
                FOR UPDATE
            )
            UPDATE forms_submissions s SET spam = false, delete_at = s.normal_delete_at
            FROM old WHERE s.id = old.id
            RETURNING s.id
            """,
            r => r.GetGuid(0), ct, Sql.Text(site), Sql.Uuid(formId), Sql.UuidArray(ids), Sql.Time(now)).ConfigureAwait(false);
        return new FormSpamChanges(cleared, cleared);
    }

    public async ValueTask<IReadOnlyList<Guid>> DeleteAsync(string site, Guid formId, IReadOnlyCollection<Guid> ids,
        DateTimeOffset now, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return [];
        }
        var removed = await ListAsync(
            """
            WITH old AS (
                SELECT id FROM forms_submissions
                WHERE site_id = $1 AND form_id = $2 AND id = ANY($3::uuid[]) AND delete_at > $4
                ORDER BY id
                FOR UPDATE
            )
            DELETE FROM forms_submissions s USING old WHERE s.id = old.id RETURNING s.id
            """,
            r => r.GetGuid(0), ct, Sql.Text(site), Sql.Uuid(formId), Sql.UuidArray(ids), Sql.Time(now)).ConfigureAwait(false);
        if (removed.Count > 0)
        {
            await ExecuteAsync("DELETE FROM forms_submission_emails WHERE submission_id = ANY($1::uuid[])", ct, Sql.UuidArray(removed)).ConfigureAwait(false);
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
        // Two saves of one form run one after the other, so each list stands whole and neither fails on the key.
        await ListAsync("SELECT pg_advisory_xact_lock(hashtext('aronia.forms.recipients:' || $1))", _ => 0, ct, Sql.Text(formId.ToString("D")))
            .ConfigureAwait(false);
        if (expected is not null)
        {
            var current = await ListAsync("SELECT email FROM forms_recipients WHERE form_id = $1 ORDER BY position",
                r => r.GetString(0), ct, Sql.Uuid(formId)).ConfigureAwait(false);
            if (!FormRecipientLists.Same(current, expected))
            {
                return false;
            }
        }
        await ExecuteAsync("DELETE FROM forms_recipients WHERE form_id = $1", ct, Sql.Uuid(formId)).ConfigureAwait(false);
        for (var i = 0; i < recipients.Count; i++)
        {
            await ExecuteAsync(
                "INSERT INTO forms_recipients (form_id, site_id, position, email) VALUES ($1, $2, $3, $4)",
                ct, Sql.Uuid(formId), Sql.Text(site), Sql.Int(i), Sql.Text(recipients[i])).ConfigureAwait(false);
        }
        return true;
    }

    public async ValueTask<int> DeleteRecipientsWithoutFormAsync(CancellationToken ct) =>
        await ExecuteAsync(
            "DELETE FROM forms_recipients WHERE NOT EXISTS (SELECT 1 FROM entries e WHERE e.id = form_id)",
            ct).ConfigureAwait(false);

    // The newest deletion of an entry, found by entry_id and position in events_entry; no such event left counts as
    // deleted long ago.
    private const string DeletedAt =
        "COALESCE((SELECT ev.at FROM events ev WHERE ev.entry_id = e.id AND ev.type = 'entry.deleted' ORDER BY ev.position DESC LIMIT 1), '-infinity'::timestamptz)";

    public async ValueTask<IReadOnlyList<Guid>> ListPrunableRecipientFormsAsync(DateTimeOffset deletedBefore, int limit, CancellationToken ct)
    {
        if (limit <= 0)
        {
            return [];
        }
        return await ListAsync(
            $"""
            SELECT e.id FROM entries e
            WHERE e.lifecycle = 'deleted'
              AND EXISTS (SELECT 1 FROM forms_recipients r WHERE r.form_id = e.id)
              AND NOT EXISTS (SELECT 1 FROM forms_submissions s WHERE s.form_id = e.id)
              AND {DeletedAt} < $1
            ORDER BY e.id
            LIMIT $2
            """,
            r => r.GetGuid(0), ct, Sql.Time(deletedBefore), Sql.Int(limit)).ConfigureAwait(false);
    }

    public async ValueTask<int> DeletePrunableRecipientsAsync(IReadOnlyList<Guid> formIds, DateTimeOffset deletedBefore, CancellationToken ct) =>
        formIds.Count == 0
            ? 0
            : await ExecuteAsync(
                $"""
                DELETE FROM forms_recipients
                WHERE form_id = ANY($1::uuid[])
                  AND EXISTS (
                      SELECT 1 FROM entries e
                      WHERE e.id = forms_recipients.form_id
                        AND e.lifecycle = 'deleted'
                        AND NOT EXISTS (SELECT 1 FROM forms_submissions s WHERE s.form_id = e.id)
                        AND {DeletedAt} < $2)
                """,
                ct, Sql.UuidArray(formIds), Sql.Time(deletedBefore)).ConfigureAwait(false);

    public async ValueTask<int> PruneAsync(DateTimeOffset now, int batch, CancellationToken ct)
    {
        if (batch <= 0)
        {
            return 0;
        }
        var removed = await ListAsync(
            """
            DELETE FROM forms_submissions WHERE id IN (
                SELECT id FROM forms_submissions WHERE delete_at <= $1 ORDER BY delete_at, id LIMIT $2 FOR UPDATE SKIP LOCKED
            ) AND delete_at <= $1
            RETURNING id
            """,
            r => r.GetGuid(0), ct, Sql.Time(now), Sql.Int(batch)).ConfigureAwait(false);
        if (removed.Count > 0)
        {
            await ExecuteAsync("DELETE FROM forms_submission_emails WHERE submission_id = ANY($1::uuid[])", ct, Sql.UuidArray(removed)).ConfigureAwait(false);
        }
        return removed.Count;
    }

    public async ValueTask<int> ClearHandledByAsync(string userId, CancellationToken ct) =>
        await ExecuteAsync("UPDATE forms_submissions SET handled_by = NULL WHERE handled_by = $1", ct, Sql.Text(userId)).ConfigureAwait(false);
}
