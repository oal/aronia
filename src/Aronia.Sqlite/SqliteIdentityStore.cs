using Microsoft.Data.Sqlite;
using Aronia.Storage;

namespace Aronia.Sqlite;

internal sealed partial class SqliteIdentityStore(SqliteSession session) : SqliteStoreBase(session), IIdentityStore
{
    public async ValueTask LockUserAccessAsync(string userId, bool exclusive, CancellationToken ct) => await Session.BecomeWriterAsync(ct).ConfigureAwait(false);

    private const string UserColumns = "id, email, name, created_at, last_sign_in_at, invited_at, invited_by, disabled_at, language";

    private static UserRow MapUser(SqliteDataReader r) => new(r.GetString(0), r.GetText(1), r.GetText(2), r.GetTime(3), r.GetTimeOrNull(4))
    {
        InvitedAt = r.GetTimeOrNull(5),
        InvitedBy = r.IsDBNull(6) ? null : r.GetActor(6),
        DisabledAt = r.GetTimeOrNull(7),
        Language = r.GetText(8),
    };

    public ValueTask<UserRow?> GetUserAsync(string id, CancellationToken ct) =>
        SingleAsync($"SELECT {UserColumns} FROM users WHERE id = $1", MapUser, ct, Sql.Text(id));
}
