namespace Aronia.Operations.Users;

/// <summary>
/// What a module keeps by user in tables of its own. <c>users.delete</c> asks every one to remove a deleted user's once the deletion has
/// committed: a failure is logged and doesn't bring the user back, so such rows have a retention of their own too.
/// </summary>
public interface IUserRecords
{
    Task DeleteUserAsync(string userId, CancellationToken cancellationToken);
}
