namespace Aronia.Generators.Tests;

public sealed class OperationCatalogGeneratorTests
{
    private const string Header = """
        using System.Threading;
        using System.Threading.Tasks;
        using Aronia.Operations;

        namespace Sample.Ops;

        [OperationCatalog]
        public static partial class SampleOperations;

        public sealed record Greeting(string Text);
        """;

    [Fact]
    public void A_catalog_in_the_global_namespace_compiles()
    {
        var run = GeneratorHarness.RunGenerator(new OperationCatalogGenerator(), """
            using System.Threading;
            using System.Threading.Tasks;
            using Aronia.Operations;

            [OperationCatalog]
            public static partial class GlobalOperations;

            [Operation("greetings.say", Effect = Effect.Read, Scope = "greetings:read")]
            public sealed record SayHello(string Name) : IOperation<string>;

            internal sealed class SayHelloHandler : IOperationHandler<SayHello, string>
            {
                public ValueTask<string> Handle(SayHello op, OperationContext ctx, CancellationToken ct) => ValueTask.FromResult(op.Name);
            }
            """);

        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        Assert.DoesNotContain("namespace ", run.Source("GlobalOperations.Catalog.g.cs"), StringComparison.Ordinal);
        Assert.Contains("OperationDescriptor.Create<global::SayHello, string, global::SayHelloHandler>", run.Source("GlobalOperations.Catalog.g.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public void Keyword_names_in_the_catalog_compile()
    {
        var run = GeneratorHarness.RunGenerator(new OperationCatalogGenerator(), """
            using System.Threading;
            using System.Threading.Tasks;
            using Aronia.Operations;

            namespace Shop.@class;

            [OperationCatalog]
            public static partial class @event;

            public enum @object { @class }

            [Operation("greetings.say", Effect = Effect.Read, Scope = "greetings:read")]
            [OperationReasons(@object.@class)]
            public sealed record @class(string Name) : IOperation<string>;

            internal sealed class Greeter : IOperationHandler<@class, string>
            {
                public ValueTask<string> Handle(@class op, OperationContext ctx, CancellationToken ct) => ValueTask.FromResult(op.Name);
            }
            """);

        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        Assert.Equal(["event.Catalog.g.cs"], run.HintNames);
        var catalog = run.Source("event.Catalog.g.cs");
        Assert.Contains("namespace Shop.@class;", catalog, StringComparison.Ordinal);
        Assert.Contains("partial class @event", catalog, StringComparison.Ordinal);
        Assert.Contains("OperationDescriptor.Create<global::Shop.@class.@class, string, global::Shop.@class.Greeter>", catalog, StringComparison.Ordinal);
        Assert.Contains("ReasonRef.From(global::Shop.@class.@object.@class)", catalog, StringComparison.Ordinal);
    }

    [Fact]
    public void Binds_operations_to_handlers_with_metadata_and_http_projection()
    {
        var run = GeneratorHarness.RunGenerator(new OperationCatalogGenerator(), Header + """

            [Operation("greetings.say", Effect = Effect.Write, Scope = "greetings:write", Summary = "Say hello.", Idempotent = true,
                Permissions = ["greetings.say"], Destructive = true, LongRunning = true, MaxInputBytes = InputSizes.Content, MaxInputBytesSetting = "Greetings:MaxRequestBytes")]
            [HttpEndpoint("POST", "greetings", SuccessStatus = 201)]
            [OperationExample("Greet Kari", "{ \"name\": \"Kari\" }")]
            [OperationReasons(Aronia.Problems.ConflictReason.RevisionMismatch, Aronia.Problems.NotFoundReason.Entry)]
            public sealed record SayHello(string Name) : IOperation<Greeting>;

            [Operation("greetings.get", Effect = Effect.Read, Scope = "greetings:read", Summary = "Read a greeting.")]
            public sealed record GetGreeting(string Name) : IOperation<Greeting>;

            internal sealed class SayHelloHandler : IOperationHandler<SayHello, Greeting>
            {
                public ValueTask<Greeting> Handle(SayHello op, OperationContext ctx, CancellationToken ct) => ValueTask.FromResult(new Greeting("Hello " + op.Name));
            }

            internal sealed class GetGreetingHandler : IOperationHandler<GetGreeting, Greeting>
            {
                public ValueTask<Greeting> Handle(GetGreeting op, OperationContext ctx, CancellationToken ct) => ValueTask.FromResult(new Greeting(op.Name));
            }
            """);

        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        Snapshot.Match("Catalog.SampleOperations", run.Source("SampleOperations.Catalog.g.cs"));
    }

    [Theory]
    [InlineData("ARN0101", """
        [Operation("a.b", Effect = Effect.Read, Scope = "a:read")] public sealed record A : IOperation<Greeting>;
        """)]
    [InlineData("ARN0102", """
        [Operation("a.b", Effect = Effect.Read, Scope = "a:read")] public sealed record A : IOperation<Greeting>;
        internal sealed class H1 : IOperationHandler<A, Greeting> { public ValueTask<Greeting> Handle(A op, OperationContext ctx, CancellationToken ct) => default; }
        internal sealed class H2 : IOperationHandler<A, Greeting> { public ValueTask<Greeting> Handle(A op, OperationContext ctx, CancellationToken ct) => default; }
        """)]
    [InlineData("ARN0103", """
        [Operation("a.b", Effect = Effect.Read, Scope = "a:read")] public sealed record A : IOperation<Greeting>;
        [Operation("a.b", Effect = Effect.Read, Scope = "a:read")] public sealed record B : IOperation<Greeting>;
        internal sealed class HA : IOperationHandler<A, Greeting> { public ValueTask<Greeting> Handle(A op, OperationContext ctx, CancellationToken ct) => default; }
        internal sealed class HB : IOperationHandler<B, Greeting> { public ValueTask<Greeting> Handle(B op, OperationContext ctx, CancellationToken ct) => default; }
        """)]
    [InlineData("ARN0104", """
        [Operation("a.b", Effect = Effect.Read, Scope = "a:read")] public sealed record A;
        """)]
    public void Reports_catalog_errors(string id, string declarations)
    {
        var run = GeneratorHarness.RunGenerator(new OperationCatalogGenerator(), Header + "\n" + declarations);
        Assert.Contains(run.GeneratorDiagnostics, d => d.Id == id);
    }

    private const string Handler = """
        internal sealed class H : IOperationHandler<A, Greeting> { public ValueTask<Greeting> Handle(A op, OperationContext ctx, CancellationToken ct) => default; }
        """;

    [Theory]
    [InlineData("", "effect and its scope: set Effect and Scope on [Operation]")]
    [InlineData(", Effect = Effect.Write", "scope: set Scope on [Operation]")]
    [InlineData(", Effect = Effect.Write, Scope = \"\"", "scope: set Scope on [Operation]")]
    [InlineData(", Effect = Effect.Write, Scope = null!", "scope: set Scope on [Operation]")]
    [InlineData(", Scope = Scopes.ContentRead", "effect: set Effect on [Operation]")]
    [InlineData(", Scope = Scopes.None, Permissions = [\"a.b\"]", "effect: set Effect on [Operation]")]
    public void An_operation_names_its_effect_and_its_scope(string named, string missing)
    {
        var run = GeneratorHarness.RunGenerator(new OperationCatalogGenerator(), $"{Header}\n[Operation(\"a.b\"{named})] public sealed record A : IOperation<Greeting>;\n{Handler}");
        var diagnostic = Assert.Single(run.GeneratorDiagnostics);
        Assert.Equal(("ARN0105", Microsoft.CodeAnalysis.DiagnosticSeverity.Error), (diagnostic.Id, diagnostic.Severity));
        Assert.StartsWith($"The operation 'a.b' doesn't name its {missing}", diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public void An_operation_that_needs_no_scope_says_so_and_has_none_in_the_catalog()
    {
        var run = GeneratorHarness.RunGenerator(new OperationCatalogGenerator(),
            $"{Header}\n[Operation(\"a.b\", Effect = Effect.Read, Scope = Scopes.None)] public sealed record A : IOperation<Greeting>;\n{Handler}");
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        Assert.Contains("""OperationMetadata("a.b", (global::Aronia.Operations.Effect)0, "", """, run.Source("SampleOperations.Catalog.g.cs"), StringComparison.Ordinal);
    }
}
