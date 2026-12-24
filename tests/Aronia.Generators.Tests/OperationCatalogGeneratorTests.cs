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
        [Operation("a.b")] public sealed record A : IOperation<Greeting>;
        """)]
    [InlineData("ARN0102", """
        [Operation("a.b")] public sealed record A : IOperation<Greeting>;
        internal sealed class H1 : IOperationHandler<A, Greeting> { public ValueTask<Greeting> Handle(A op, OperationContext ctx, CancellationToken ct) => default; }
        internal sealed class H2 : IOperationHandler<A, Greeting> { public ValueTask<Greeting> Handle(A op, OperationContext ctx, CancellationToken ct) => default; }
        """)]
    [InlineData("ARN0103", """
        [Operation("a.b")] public sealed record A : IOperation<Greeting>;
        [Operation("a.b")] public sealed record B : IOperation<Greeting>;
        internal sealed class HA : IOperationHandler<A, Greeting> { public ValueTask<Greeting> Handle(A op, OperationContext ctx, CancellationToken ct) => default; }
        internal sealed class HB : IOperationHandler<B, Greeting> { public ValueTask<Greeting> Handle(B op, OperationContext ctx, CancellationToken ct) => default; }
        """)]
    [InlineData("ARN0104", """
        [Operation("a.b")] public sealed record A;
        """)]
    public void Reports_catalog_errors(string id, string declarations)
    {
        var run = GeneratorHarness.RunGenerator(new OperationCatalogGenerator(), Header + "\n" + declarations);
        Assert.Contains(run.GeneratorDiagnostics, d => d.Id == id);
    }
}
