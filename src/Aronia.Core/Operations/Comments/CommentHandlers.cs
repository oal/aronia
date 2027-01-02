namespace Aronia.Operations.Comments;

internal sealed class ListCommentsHandler : IOperationHandler<ListComments, CommentList>
{
    public ValueTask<CommentList> Handle(ListComments op, OperationContext ctx, CancellationToken ct) => throw new NotImplementedException();
}

internal sealed class CreateCommentHandler : IOperationHandler<CreateComment, CommentView>
{
    public ValueTask<CommentView> Handle(CreateComment op, OperationContext ctx, CancellationToken ct) => throw new NotImplementedException();
}

internal sealed class ReplyToCommentHandler : IOperationHandler<ReplyToComment, CommentView>
{
    public ValueTask<CommentView> Handle(ReplyToComment op, OperationContext ctx, CancellationToken ct) => throw new NotImplementedException();
}

internal sealed class MarkCommentFixedHandler : IOperationHandler<MarkCommentFixed, CommentView>
{
    public ValueTask<CommentView> Handle(MarkCommentFixed op, OperationContext ctx, CancellationToken ct) => throw new NotImplementedException();
}

internal sealed class ResolveCommentHandler : IOperationHandler<ResolveComment, CommentView>
{
    public ValueTask<CommentView> Handle(ResolveComment op, OperationContext ctx, CancellationToken ct) => throw new NotImplementedException();
}

internal sealed class ReopenCommentHandler : IOperationHandler<ReopenComment, CommentView>
{
    public ValueTask<CommentView> Handle(ReopenComment op, OperationContext ctx, CancellationToken ct) => throw new NotImplementedException();
}

internal sealed class DeleteCommentHandler : IOperationHandler<DeleteComment, CommentDeleted>
{
    public ValueTask<CommentDeleted> Handle(DeleteComment op, OperationContext ctx, CancellationToken ct) => throw new NotImplementedException();
}
