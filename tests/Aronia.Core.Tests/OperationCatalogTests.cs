using Aronia.Operations;

namespace Aronia.Core.Tests;

/// <summary>Every operation has a JSON contract: a start checks a module's, and this checks Aronia's own, which a start leaves out.</summary>
public sealed class OperationCatalogTests
{
    private sealed record Unknown : IOperation<string>;

    private sealed class UnknownHandler : IOperationHandler<Unknown, string>
    {
        public ValueTask<string> Handle(Unknown op, OperationContext ctx, CancellationToken ct) => ValueTask.FromResult("");
    }

    [Fact]
    public void Aronias_own_operations_have_their_json_contracts()
    {
        var catalog = new OperationCatalog(CoreOperations.Descriptors);
        Assert.NotEmpty(catalog.Operations);
        Assert.All(catalog.Operations, operation =>
        {
            Assert.Equal(operation.InputType, catalog.InputInfo(operation).Type);
            Assert.Equal(operation.ResultType, catalog.ResultInfo(operation).Type);
        });
    }

    [Fact]
    public void A_modules_operation_without_a_json_contract_is_refused_at_the_start()
    {
        var descriptor = OperationDescriptor.Create<Unknown, string, UnknownHandler>(
            new OperationMetadata("example.unknown", Effect.Read, Scopes.ContentRead, "Unknown", false), null);
        var refused = Assert.Throws<InvalidOperationException>(() => new OperationCatalog([.. CoreOperations.Descriptors, descriptor]));
        Assert.Contains("'example.unknown' has no JSON contract for Unknown", refused.Message, StringComparison.Ordinal);
    }
}
