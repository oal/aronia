using System.Globalization;
using Aronia.Operations;
using Aronia.Operations.Access;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Aronia.Generators.Tests;

/// <summary>ARN0106: an operation that does more than read and asks its caller for no permission.</summary>
public sealed class OperationPermissionAnalyzerTests
{
    private static async Task<IReadOnlyList<Diagnostic>> RunAsync(string operation)
    {
        var run = GeneratorHarness.RunGenerator(new OperationCatalogGenerator(), $$"""
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Aronia.Operations;
            using Aronia.Operations.Access;
            namespace Shop;
            [OperationCatalog] public static partial class ShopOperations;
            public sealed record Done;
            {{operation}}
            internal sealed class H : IOperationHandler<A, Done> { public ValueTask<Done> Handle(A op, OperationContext ctx, CancellationToken ct) => default; }
            """);
        Assert.All(run.Result.Results, r => Assert.Null(r.Exception));
        var output = run.Output;
        Assert.Empty(output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        return await output.WithAnalyzers([new OperationPermissionAnalyzer()]).GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);
    }

    private static string Declare(string named) => $"[Operation(\"orders.refund\", {named})] public sealed record A : IOperation<Done>;";

    [Theory]
    [InlineData("Effect = Effect.Write, Scope = Scopes.Admin", "admin")]
    [InlineData("Effect = Effect.Write, Scope = \"orders:write\"", "orders:write")]
    [InlineData("Effect = Effect.Write, Scope = Scopes.None", "none")]
    [InlineData("Effect = Effect.Publish, Scope = Scopes.Admin", "admin")]
    [InlineData("Effect = Effect.Destructive, Scope = Scopes.Admin", "admin")]
    [InlineData("Effect = Effect.External, Scope = Scopes.Admin", "admin")]
    // Naming none is not naming one.
    [InlineData("Effect = Effect.Write, Scope = Scopes.Admin, Permissions = []", "admin")]
    [InlineData("Effect = Effect.Write, Scope = Scopes.Admin, Permissions = null", "admin")]
    public async Task Warns_of_a_write_that_asks_for_no_permission(string named, string scope)
    {
        var found = Assert.Single(await RunAsync(Declare(named)));
        Assert.Equal(("ARN0106", DiagnosticSeverity.Warning), (found.Id, found.Severity));
        Assert.Equal($"Operation(\"orders.refund\", {named})", found.Location.SourceTree!.GetText(TestContext.Current.CancellationToken).ToString(found.Location.SourceSpan));
        Assert.StartsWith($"The operation 'orders.refund' writes but asks its caller for no permission, and its scope '{scope}' implies none: everyone who can sign in may run it",
            found.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Effect = Effect.Read, Scope = Scopes.Admin")]
    [InlineData("Effect = Effect.Read, Scope = \"orders:read\"")]
    [InlineData("Effect = Effect.Read, Scope = Scopes.None")]
    [InlineData("Effect = Effect.Write, Scope = Scopes.Admin, Permissions = [Permissions.UsersManage]")]
    [InlineData("Effect = Effect.Write, Scope = \"orders:write\", Permissions = [\"orders.refund\"]")]
    [InlineData("Effect = Effect.Write, Scope = Scopes.None, Permissions = new[] { \"orders.refund\" }")]
    public async Task Says_nothing_of_a_read_or_a_named_permission(string named) => Assert.Empty(await RunAsync(Declare(named)));

    [Fact]
    public async Task Says_nothing_where_the_input_names_the_permissions() => Assert.Empty(await RunAsync("""
        [Operation("orders.refund", Effect = Effect.Write, Scope = Scopes.Admin)]
        public sealed record A : IOperation<Done>, IRequiresPermissions { public IEnumerable<string> RequiredPermissions => ["orders.refund"]; }
        """));

    [Fact]
    public async Task Is_silenced_where_it_is_meant() => Assert.Empty(await RunAsync($"""
        #pragma warning disable ARN0106 // Everyone who signs in may.
        {Declare("Effect = Effect.Write, Scope = Scopes.None")}
        #pragma warning restore ARN0106
        """));

    /// <summary>The analyzer can't call the policy's rule, so every scope is asked both.</summary>
    [Fact]
    public async Task Warns_of_exactly_the_scopes_the_policy_asks_no_permission_for()
    {
        foreach (var scope in Scopes.All)
        {
            Assert.Equal(AccessRules.PermissionOf(scope) is null, (await RunAsync(Declare($"Effect = Effect.Write, Scope = \"{scope}\""))).Count == 1);
        }
    }
}
