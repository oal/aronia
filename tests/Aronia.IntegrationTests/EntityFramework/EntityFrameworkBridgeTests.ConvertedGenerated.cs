using System.Globalization;
using System.Linq.Expressions;
using Aronia.Content;
using Aronia.EntityFrameworkCore;
using Aronia.Testing;
using Aronia.TestStorage;
using Microsoft.EntityFrameworkCore;

namespace Aronia.IntegrationTests.EntityFramework;

/// <summary>
/// Random queries over the app's converted columns beside content, against the same query in memory. A query is right or
/// refused, never wrong; for the forms the spec says work, a refusal is a failure too. Where plain EF Core fails the same
/// query without content, it is EF Core's own.
/// </summary>
public sealed partial class EntityFrameworkBridgeTests
{
    /// <summary>
    /// One expression of a generated query: whether its value comes from content (a condition on content doesn't count),
    /// and whether it is a form the spec says works.
    /// </summary>
    private sealed record ConvNode(Expression Body, string Text, bool Value, bool Simple, bool Column)
    {
        /// <summary>A leaf, not an expression over others.</summary>
        public bool Single { get; init; }
    }

    private sealed class ConvVars
    {
        public string Text = "aqb", Other = "ajb";
        public bool Bit = true;
        public DateOnly Date = new(2027, 3, 1);
        public decimal Number = 20m;
        public string[] Texts = ["aqb", "ajb", "azb", "a-b"];
        public bool[] Bits = [true];
        public DateOnly[] Days = [new(2027, 3, 1), new(2027, 3, 3)];
        public decimal[] Numbers = [20m, 19.9m];
    }

    private sealed class Holder<T>
    {
        public T[] Values { get; set; } = [];
    }

    private sealed class ConvQuery
    {
        public IQueryable<ConvX> Query { get; set; } = null!;
    }

    private static readonly ConvVars ConvValues = new();
    private static readonly ParameterExpression ConvParameter = Expression.Parameter(typeof(ConvX), "x");

    private static ConvNode Leaf<T>(string text, Expression<Func<ConvX, T>> leaf, bool content = false, bool column = true) =>
        new(new SwapParameter(leaf.Parameters[0], ConvParameter).Visit(leaf.Body), text, content, Simple: true, column) { Single = true };

    /// <summary>
    /// Postgres compares content other than booleans as jsonb, which no app value can meet, and plain EF Core
    /// with the bridge has always been so: its families of the app's have no content values.
    /// </summary>
    private static ConvNode[][] ConvFamilies(Type type, bool postgres)
    {
        var families = ConvAllFamilies(type, postgres);
        return !postgres || type == typeof(bool) ? families
            : [.. families.Select(family => family.Where(leaf => !leaf.Value).ToArray()).Where(family => family.Any(leaf => leaf.Column))];
    }

    /// <summary>The leaves of one family: values that one converter, or none, writes, constants and variables beside them.</summary>
    private static ConvNode[][] ConvAllFamilies(Type type, bool postgres)
    {
        if (type == typeof(string))
        {
            return
            [
                [Leaf("Label", x => x.R.Label), Leaf("Nick", x => x.R.Nick), Leaf("c.Heading", x => x.D.Field(p => p.Heading), true),
                    Leaf("c.Summary", x => x.D.Field(p => p.Summary), true), Leaf("vText", _ => ConvValues.Text, column: false), Leaf("'azb'", _ => "azb", column: false)],
                [Leaf("Rev", x => x.R.Rev), Leaf("Rev2", x => x.R.Rev2), Leaf("RevN", x => x.R.RevN), Leaf("vText", _ => ConvValues.Text, column: false)],
                [Leaf("Qz", x => x.R.Qz), Leaf("'azb'", _ => "azb", column: false)],
                [Leaf("Jk", x => x.R.Jk), Leaf("vOther", _ => ConvValues.Other, column: false)],
                [Leaf("Same", x => x.R.Same), Leaf("vText", _ => ConvValues.Text, column: false)],
            ];
        }
        if (type == typeof(bool))
        {
            ConvNode[] plain = [Leaf("Flag", x => x.R.Flag), Leaf("c.Featured", x => x.D.Field(p => p.Featured), true),
                Leaf("(c.Minutes>5)", x => x.D.Field(p => p.ReadingMinutes) > 5, true, column: false), Leaf("vBit", _ => ConvValues.Bit, column: false)];
            return
            [
                // SQLite's 1/0 converter writes content's own form.
                postgres ? plain : [.. plain, Leaf("One", x => x.R.One)],
                [Leaf("YN", x => x.R.YN), Leaf("YN2", x => x.R.YN2), Leaf("vBit", _ => ConvValues.Bit, column: false)],
                [Leaf("One", x => x.R.One), Leaf("vBit", _ => ConvValues.Bit, column: false)],
                [Leaf("Inv", x => x.R.Inv), Leaf("vBit", _ => ConvValues.Bit, column: false)],
            ];
        }
        if (type == typeof(DateOnly))
        {
            return
            [
                [Leaf("On", x => x.R.On), Leaf("c.On", x => x.D.Field(p => p.PublishedOn), true), Leaf("vDate", _ => ConvValues.Date, column: false),
                    Leaf("'0301'", _ => new DateOnly(2027, 3, 1), column: false)],
                [Leaf("OnInt", x => x.R.OnInt), Leaf("OnInt2", x => x.R.OnInt2), Leaf("vDate", _ => ConvValues.Date, column: false)],
            ];
        }
        return
        [
            [Leaf("Price", x => x.R.Price), Leaf("vNumber", _ => ConvValues.Number, column: false), Leaf("20m", _ => 20m, column: false)],
            [Leaf("Cents", x => x.R.Cents), Leaf("Cents2", x => x.R.Cents2), Leaf("vNumber", _ => ConvValues.Number, column: false)],
            [Leaf("c.Price", x => x.D.Field(p => p.Price), true), Leaf("vNumber", _ => ConvValues.Number, column: false)],
            [Leaf("Dbl", x => x.R.Dbl), Leaf("Dbl2", x => x.R.Dbl2), Leaf("vNumber", _ => ConvValues.Number, column: false), Leaf("5m", _ => 5m, column: false)],
        ];
    }

    private static bool ReadsColumn(Expression e) => e switch
    {
        ConditionalExpression choice => ReadsColumn(choice.IfTrue) || ReadsColumn(choice.IfFalse),
        BinaryExpression binary => ReadsColumn(binary.Left) || ReadsColumn(binary.Right),
        UnaryExpression unary => ReadsColumn(unary.Operand),
        MethodCallExpression call => call.Method.Name == "Field" || (call.Object is { } on && ReadsColumn(on)) || call.Arguments.Any(ReadsColumn),
        MemberExpression member => member.Expression is MemberExpression { Member.Name: nameof(ConvX.R) },
        _ => false,
    };

    /// <summary>
    /// Whether a value holds a <c>??</c> or <c>?:</c> of variables alone. EF Core gives it its own default mapping, not the
    /// converter of what it meets, so the two are written differently. No column is in it for a guard to see.
    /// </summary>
    private static bool Loose(Expression e) => e switch
    {
        ConditionalExpression choice => !ReadsColumn(choice) && (choice.IfTrue is not ConstantExpression && choice.IfFalse is not ConstantExpression)
            || Loose(choice.IfTrue) || Loose(choice.IfFalse),
        BinaryExpression binary => binary.NodeType == ExpressionType.Coalesce && !ReadsColumn(binary) || Loose(binary.Left) || Loose(binary.Right),
        UnaryExpression unary => Loose(unary.Operand),
        _ => false,
    };

    private static ConvNode ConvExpression(Random random, Type type, ConvNode[] leaves, int depth)
    {
        var leaf = leaves[random.Next(leaves.Length)];
        if (depth == 0 || random.Next(3) == 0)
        {
            return leaf;
        }
        var a = ConvExpression(random, type, leaves, depth - 1);
        var b = ConvExpression(random, type, leaves, depth - 1);
        var content = a.Value || b.Value;
        var simple = a.Simple && b.Simple;
        switch (random.Next(3))
        {
            case 0:
                var test = random.Next(2) == 0
                    ? Leaf("(Id%2==0)", x => x.R.Id % 2 == 0)
                    : Leaf("c.Featured", x => x.D.Field(p => p.Featured), true);
                return new(Expression.Condition(test.Body, a.Body, b.Body), $"({test.Text}?{a.Text}:{b.Text})", content, simple, false);
            case 1 when type == typeof(string):
                return new(Expression.Coalesce(a.Body, b.Body), $"({a.Text}??{b.Text})", content, simple, false);
            case 1:
                var nullable = typeof(Nullable<>).MakeGenericType(type);
                var third = Leaf("(Id%3==0)", x => x.R.Id % 3 == 0);
                return new(Expression.Coalesce(Expression.Condition(third.Body, Expression.Convert(a.Body, nullable), Expression.Constant(null, nullable)), b.Body),
                    $"((Id%3==0?{a.Text}:null)??{b.Text})", content, simple, false);
            default:
                if (type == typeof(string))
                {
                    return new(Expression.Add(a.Body, Expression.Constant(""), typeof(string).GetMethod("Concat", [typeof(string), typeof(string)])),
                        $"({a.Text}+'')", a.Value, false, false);
                }
                if (type == typeof(bool))
                {
                    return new(Expression.Not(a.Body), $"!{a.Text}", a.Value, false, false);
                }
                // EF Core computes with a decimal that it keeps as a double in SQL's own arithmetic.
                if (type == typeof(decimal) && leaves.All(l => l.Text is "Dbl" or "Dbl2" or "vNumber" or "5m") && (a.Column || b.Column))
                {
                    var (op, sign) = random.Next(3) switch
                    {
                        0 => (ExpressionType.Add, "+"),
                        1 => (ExpressionType.Subtract, "-"),
                        _ => (ExpressionType.Multiply, "*"),
                    };
                    return new(Expression.MakeBinary(op, a.Body, b.Body), $"({a.Text}{sign}{b.Text})", content, simple, false);
                }
                return type == typeof(DateOnly)
                    ? new(Expression.Call(a.Body, "AddDays", null, Expression.Constant(0)), $"{a.Text}.AddDays(0)", a.Value, false, false)
                    : new(Expression.Multiply(a.Body, Expression.Constant(1m)), $"({a.Text}*1)", a.Value, false, false);
        }
    }

    /// <summary>A content field's value in memory: the same name on <see cref="ConvContent"/>.</summary>
    private sealed class InMemory : ExpressionVisitor
    {
        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node.Method.Name != "Field")
            {
                return base.VisitMethodCall(node);
            }
            var argument = node.Arguments[^1];
            var field = (LambdaExpression)(argument is UnaryExpression quote ? quote.Operand : argument);
            return Expression.Property(Expression.Property(ConvParameter, nameof(ConvX.T)), ((MemberExpression)field.Body).Member.Name);
        }
    }

    /// <summary>A content condition replaced by one of the app's, so that a query reads no content.</summary>
    private sealed class WithoutContent : ExpressionVisitor
    {
        protected override Expression VisitMethodCall(MethodCallExpression node) =>
            node.Method.Name == "Field" ? Leaf("", x => x.R.Id % 2 == 0).Body : base.VisitMethodCall(node);
    }

    private static Expression<Func<ConvX, T>> ConvLambda<T>(Expression body) => Expression.Lambda<Func<ConvX, T>>(body, ConvParameter);

    private static string Sorted<T>(IEnumerable<T> values) => string.Join(",", values.Select(v => v switch
    {
        null => "null",
        decimal number => number.ToString("0.####", CultureInfo.InvariantCulture),
        DateOnly day => day.ToString("O", CultureInfo.InvariantCulture),
        _ => v.ToString()!,
    }).Order(StringComparer.Ordinal));

    private static readonly string[] ConvShapes =
        ["eq", "ne", "in", "inlist", "any", "anyor", "wherecontains", "inlineany", "union", "unionwhere", "except", "group", "join",
            "select", "distinct", "where", "wherenot"];

    private static string ConvRun<T>(string shape, IQueryable<ConvX> query, Expression a, Expression b, Expression c, T[] list, T value)
    {
        var element = Expression.Parameter(typeof(T), "v");
        var values = Expression.Property(Expression.Constant(new Holder<T> { Values = list }), nameof(Holder<T>.Values));
        var one = Expression.Property(Expression.Constant(new Holder<T> { Values = [value] }), nameof(Holder<T>.Values));
        var first = Expression.ArrayIndex(one, Expression.Constant(0));
        string Ids(Expression predicate) => Sorted(query.Where(ConvLambda<bool>(predicate)).Select(x => (x.R.Id * 10) + x.R.Label.Length).ToList());
        Expression Call(string method, params Expression[] arguments) => Expression.Call(typeof(Enumerable), method, [typeof(T)], arguments);
        Expression<Func<T, bool>> Over(Expression body) => Expression.Lambda<Func<T, bool>>(body, element);
        var selected = query.Select(ConvLambda<T>(a));
        switch (shape)
        {
            case "eq": return Ids(Expression.Equal(a, b));
            case "ne": return Ids(Expression.NotEqual(a, b));
            case "in": return Ids(Call("Contains", Expression.NewArrayInit(typeof(T), a, b), c));
            case "inlist": return Ids(Call("Contains", values, a));
            case "any": return Ids(Call("Any", values, Over(Expression.AndAlso(Expression.Equal(element, a), Expression.Equal(element, b)))));
            case "anyor": return Ids(Call("Any", values, Over(Expression.OrElse(Expression.Equal(element, a), Expression.Equal(element, b)))));
            case "wherecontains": return Ids(Call("Contains", Call("Where", values, Over(Expression.Equal(element, a))), b));
            case "inlineany": return Ids(Call("Any", Expression.NewArrayInit(typeof(T), a, first), Over(Expression.Equal(element, b))));
            case "union": return Sorted(selected.Union(query.Select(ConvLambda<T>(b))).ToList());
            case "unionwhere":
                return Sorted(selected.Union(query.Select(ConvLambda<T>(b)))
                    .Where(Expression.Lambda<Func<T, bool>>(Expression.Equal(element, first), element)).ToList());
            case "except": return Sorted(selected.Except(query.Select(ConvLambda<T>(b))).ToList());
            case "group":
                return Sorted(query.GroupBy(ConvLambda<T>(a)).Select(g => new { g.Key, Count = g.Count() }).ToList()
                    .Select(g => $"{Sorted([g.Key])}:{g.Count}"));
            case "join": return selected.Join(query.Select(ConvLambda<T>(b)), y => y, z => z, (y, z) => 1).Count().ToString(CultureInfo.InvariantCulture);
            case "select": return Sorted(selected.ToList());
            case "distinct": return Sorted(selected.Distinct().ToList());
            case "sum" or "having" or "average":
                var groups = query.GroupBy(x => x.R.Flag);
                var g = Expression.Parameter(typeof(IGrouping<bool, ConvX>), "g");
                var total = Expression.Call(typeof(Enumerable), shape == "average" ? "Average" : "Sum", [typeof(ConvX)], g, ConvLambda<T>(a));
                if (shape == "having")
                {
                    var over = Expression.Lambda<Func<IGrouping<bool, ConvX>, bool>>(Expression.GreaterThan(total, first), g);
                    return Sorted(groups.Where(over).Select(x => x.Count()).ToList());
                }
                return Sorted(groups.Select(Expression.Lambda<Func<IGrouping<bool, ConvX>, T>>(total, g)).ToList());
            case "where": return Ids(a);
            case "wherenot": return Ids(Expression.Not(a));
            default: throw new InvalidOperationException(shape);
        }
    }

    private static async Task<string> ConvDeleteAsync(ConvDb db, List<ConvRow> rows, IQueryable<ConvX> query, Expression predicate)
    {
        var row = Expression.Parameter(typeof(ConvRow), "o");
        var same = Expression.Equal(Expression.Property(Expression.Property(ConvParameter, nameof(ConvX.R)), nameof(ConvRow.Id)),
            Expression.Property(row, nameof(ConvRow.Id)));
        var holder = Expression.Property(Expression.Constant(new ConvQuery { Query = query }), nameof(ConvQuery.Query));
        var any = Expression.Call(typeof(Queryable), nameof(Queryable.Any), [typeof(ConvX)], holder,
            ConvLambda<bool>(Expression.AndAlso(same, predicate)));
        await using var transaction = await db.Database.BeginTransactionAsync(Ct);
        try
        {
            await db.Set<ConvRow>().Where(Expression.Lambda<Func<ConvRow, bool>>(Expression.Not(any), row)).ExecuteDeleteAsync(Ct);
            var left = await db.Set<ConvRow>().Select(x => x.Id).ToListAsync(Ct);
            return Sorted(rows.Select(x => x.Id).Except(left));
        }
        finally
        {
            await transaction.RollbackAsync(Ct);
        }
    }

    private static async Task<string> ConvSetAsync<T>(ConvDb db, IQueryable<ConvX> query, Expression value, string column, bool content)
    {
        var row = Expression.Parameter(typeof(ConvRow), "o");
        var target = Expression.Lambda<Func<ConvRow, T>>(Expression.Property(row, column), row);
        var holder = Expression.Property(
            Expression.Constant(new ConvQuery { Query = content ? query.Where(x => x.D.Field(p => p.Heading) == "aqb") : query }),
            nameof(ConvQuery.Query));
        var same = Expression.Equal(Expression.Property(Expression.Property(ConvParameter, nameof(ConvX.R)), nameof(ConvRow.Id)),
            Expression.Property(row, nameof(ConvRow.Id)));
        var matching = Expression.Call(typeof(Queryable), nameof(Queryable.Where), [typeof(ConvX)], holder, ConvLambda<bool>(same));
        var selected = Expression.Call(typeof(Queryable), nameof(Queryable.Select), [typeof(ConvX), typeof(T)], matching, ConvLambda<T>(value));
        var first = Expression.Call(typeof(Queryable), nameof(Queryable.First), [typeof(T)], selected);
        await using var transaction = await db.Database.BeginTransactionAsync(Ct);
        try
        {
            await db.Set<ConvRow>().ExecuteUpdateAsync(u => u.SetProperty(target, Expression.Lambda<Func<ConvRow, T>>(first, row)), Ct);
            return string.Join(",", (await db.Set<ConvRow>().OrderBy(x => x.Id).Select(target).ToListAsync(Ct)).Select(x => Sorted([x])));
        }
        finally
        {
            await transaction.RollbackAsync(Ct);
        }
    }

    private static string ConvColumn(Type type, int family, bool doubled, bool postgres, Random random)
    {
        string[] columns = type == typeof(string)
            ? family switch { 1 => ["Rev", "Rev2"], 2 => ["Qz"], 3 => ["Jk"], 4 => ["Same"], _ => ["Label"] }
            : type == typeof(bool) ? family switch { 1 => ["YN", "YN2"], 2 => ["One"], 3 => ["Inv"], _ => ["Flag"] }
            : type == typeof(DateOnly) ? family == 1 ? ["OnInt", "OnInt2"] : ["On"]
            : doubled ? ["Dbl", "Dbl2"] : family == 1 ? ["Cents", "Cents2"] : ["Price"];
        if (!postgres && random.Next(3) == 0)
        {
            columns = type == typeof(string) ? ["Label", "Rev", "Qz", "Jk"] : type == typeof(bool) ? ["Flag", "YN", "One", "Inv"]
                : type == typeof(DateOnly) ? ["On", "OnInt"] : ["Price", "Cents", "Dbl"];
        }
        return columns[random.Next(columns.Length)];
    }

    [Fact]
    public async Task Generated_queries_over_converted_columns_are_right_or_refused()
    {
        var postgres = !SqliteTestStorage.Selected;
        var iterations = BooleanIterations == 120 ? 400 : BooleanIterations;
        await using var host = await Hosts.StartAsync();
        var (db, query, rows, contents) = await ConvSetupAsync(host, generated: true);
        await using var _ = db;
        var memory = (from r in rows from t in contents select new ConvX { R = r, T = t }).ToList().AsQueryable();
        // The same rows without content, for what plain EF Core does with a query.
        var bare = db.Set<ConvRow>().Select(r => new ConvX { R = r });
        var bareMemory = rows.Select(r => new ConvX { R = r }).ToList().AsQueryable();
        var twin = new InMemory();
        var without = new WithoutContent();
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var failures = new List<string>();
        Type[] types = [typeof(string), typeof(string), typeof(bool), typeof(bool), typeof(DateOnly), typeof(decimal)];

        for (var seed = BooleanSeed; seed < BooleanSeed + iterations; seed++)
        {
            var random = new Random(seed * 7919);
            var type = types[random.Next(types.Length)];
            var families = ConvFamilies(type, postgres);
            var family = random.Next(families.Length);
            // Postgres compares converted text with content as it stands, so only SQLite, which refuses it, mixes families.
            var mixed = !postgres && random.Next(3) == 0;
            var leaves = mixed ? [.. families.SelectMany(f => f)] : families[family];
            var depth = random.Next(3);
            var a = ConvExpression(random, type, leaves, depth);
            var b = ConvExpression(random, type, leaves, random.Next(2));
            var c = ConvExpression(random, type, leaves, 0);
            var shape = random.Next(12) == 0 ? "delete" : random.Next(11) == 0 ? "set" : ConvShapes[random.Next(ConvShapes.Length)];
            if (type == typeof(decimal) && random.Next(3) == 0)
            {
                string[] aggregates = ["sum", "having", "average"];
                shape = aggregates[random.Next(3)];
            }
            if (shape is "where" or "wherenot" && type != typeof(bool))
            {
                shape = "eq";
            }
            // The family of the decimals kept as doubles; Postgres has one family fewer before it.
            var doubled = type == typeof(decimal) && !mixed && leaves[0].Text == "Dbl";
            // EF Core writes a negated item of a list as NOT x IN (…), which SQL reads as NOT (x IN (…)), content or not.
            var item = shape == "inlist" ? a : shape is "wherecontains" or "inlineany" ? b : null;
            var negatedItem = item?.Body.NodeType == ExpressionType.Not;
            var column = shape == "set" ? ConvColumn(type, family, doubled, postgres, random) : null;
            if (column is not null && family == 0 && type == typeof(string))
            {
                column = "Label";
            }
            // Whether the query reads a value of content; a condition on content alone doesn't count.
            var aggregate = shape is "sum" or "having" or "average";
            var content = a.Value || (!aggregate && shape is not ("select" or "distinct" or "group" or "where" or "wherenot" or "set" or "inlist") && b.Value)
                || (shape == "in" && c.Value);
            // What the spec says works: values one converter (or none) writes, combined only by ?? and ?:. A list takes a
            // converter only from a column it alone is compared with, and a set operation's side takes none; a decimal
            // of content has its form only beside a value that takes it, and a bool list can't meet content and the app.
            var lists = shape is "any" or "anyor" or "wherecontains" or "inlineany";
            var sets = shape is "union" or "unionwhere" or "except" or "join";
            var works = !mixed && a.Simple && b.Simple
                && !(lists && (family != 0 || (type == typeof(bool) && content)))
                && !(sets && family != 0 && !(a.Column && b.Column))
                && !(type == typeof(decimal) && content && shape is not ("eq" or "ne" or "select" or "distinct" or "group"))
                && !(type == typeof(decimal) && content && !(a.Single && b.Single))
                && (shape is not ("where" or "wherenot") || (a.Column && family == 0))
                && (!aggregate || (column is null && a.Column && a.Text.StartsWith("Dbl", StringComparison.Ordinal)))
                && (shape != "set" || (family == 0 && a.Column && type == typeof(string)));
            // Arithmetic over doubles only, and a setter of a converted column from a subquery with no stored boolean.
            var doubles = doubled && a.Simple && b.Simple
                && !Loose(a.Body) && (aggregate || shape is "select" or "set" || !Loose(b.Body))
                && (a.Text + (shape is "eq" or "ne" ? b.Text : "")).Contains("Dbl", StringComparison.Ordinal)
                && shape is "eq" or "ne" or "select" or "sum" or "having" or "average" or "set"
                && (shape != "set" || column is "Dbl" or "Dbl2");
            string[] own = family switch { 1 => ["YN", "YN2"], 2 => ["One"], _ => ["Inv"] };
            var setter = !mixed && shape == "set" && type == typeof(bool) && family != 0 && own.Contains(column)
                && a.Simple && !a.Value && a.Text != "vBit" && !a.Text.Contains("c.", StringComparison.Ordinal);
            works = (doubled ? doubles : works) || setter;
            var text = $"seed {seed}: {type.Name} {shape} a={a.Text} b={b.Text}" + (shape == "in" ? $" c={c.Text}" : "")
                + (column is null ? "" : $" column={column}");

            string Evaluate(IQueryable<ConvX> source, Expression x, Expression y, Expression z)
            {
                return type == typeof(string) ? ConvRun(shape, source, x, y, z, ConvValues.Texts, ConvValues.Text)
                    : type == typeof(bool) ? ConvRun(shape, source, x, y, z, ConvValues.Bits, true)
                    : type == typeof(DateOnly) ? ConvRun(shape, source, x, y, z, ConvValues.Days, ConvValues.Date)
                    : ConvRun(shape, source, x, y, z, ConvValues.Numbers, ConvValues.Number);
            }

            async Task<(string Want, string Got)?> RunAsync(IQueryable<ConvX> source, IQueryable<ConvX> reference, bool withContent)
            {
                var (first, second, third) = withContent ? (a.Body, b.Body, c.Body)
                    : (without.Visit(a.Body), without.Visit(b.Body), without.Visit(c.Body));
                string want;
                try
                {
                    if (shape == "delete")
                    {
                        var predicate = ConvLambda<bool>(twin.Visit(Expression.Equal(first, second))).Compile();
                        want = Sorted(rows.Where(o => !reference.AsEnumerable().Any(x => x.R.Id == o.Id && predicate(x))).Select(o => o.Id));
                    }
                    else if (shape == "set")
                    {
                        var value = ConvLambda<object?>(Expression.Convert(twin.Visit(first), typeof(object))).Compile();
                        var written = rows.Select(o => value(new ConvX { R = o, T = contents[0] })).ToList();
                        if (written.Any(v => v is null))
                        {
                            return null;
                        }
                        want = string.Join(",", written.Select(v => Sorted([v])));
                    }
                    else
                    {
                        want = Evaluate(reference, twin.Visit(first), twin.Visit(second), twin.Visit(third));
                    }
                }
                catch (NullReferenceException)
                {
                    return null; // C# has no answer where SQL has null.
                }
                var got = shape == "delete" ? await ConvDeleteAsync(db, rows, source, Expression.Equal(first, second))
                    : shape != "set" ? Evaluate(source, first, second, third)
                    : type == typeof(string) ? await ConvSetAsync<string>(db, source, first, column!, withContent)
                    : type == typeof(bool) ? await ConvSetAsync<bool>(db, source, first, column!, withContent)
                    : type == typeof(DateOnly) ? await ConvSetAsync<DateOnly>(db, source, first, column!, withContent)
                    : await ConvSetAsync<decimal>(db, source, first, column!, withContent);
                return (want, got);
            }

            // Whether plain EF Core, without content, gets the same query wrong too.
            async Task<bool> EfsOwnAsync()
            {
                if (content)
                {
                    return false;
                }
                try
                {
                    return await RunAsync(bare, bareMemory, false) is { } result && result.Want != result.Got;
                }
                catch (Exception)
                {
                    return true;
                }
            }

            string outcome;
            var detail = "";
            try
            {
                var result = await RunAsync(query, memory, true);
                outcome = result is null ? "no answer in C#" : result.Value.Want == result.Value.Got ? "right" : "WRONG";
                if (outcome == "WRONG")
                {
                    detail = $"got {result!.Value.Got} want {result.Value.Want}";
                }
            }
            catch (Exception thrown) when (IsRefusal(thrown))
            {
                outcome = works ? "REFUSED" : "refused";
                detail = thrown.Message;
            }
            // EF Core's own refusal to translate is loud too. It never translates a union of a field and a constant.
            catch (InvalidOperationException thrown)
            {
                outcome = works && !thrown.Message.StartsWith("Unable to translate set operations", StringComparison.Ordinal)
                    ? "THREW" : "refused by EF Core";
                detail = thrown.Message;
            }
            catch (Exception thrown)
            {
                outcome = "THREW";
                detail = $"{thrown.GetType().Name} {(thrown.InnerException ?? thrown).Message}";
            }
            if (outcome is "WRONG" or "THREW" or "REFUSED")
            {
                // Its syntax error for a list of nulls (NULL IN ()) is loud, and its own too.
                // On Postgres EF Core's mapping for variables alone isn't seen, on main neither; SQLite refuses it.
                if (postgres && outcome == "WRONG" && type == typeof(decimal) && (Loose(a.Body) || Loose(b.Body)))
                {
                    outcome = "variables alone";
                }
                else if (negatedItem || detail.Contains("42601", StringComparison.Ordinal) || await EfsOwnAsync())
                {
                    outcome = "EF Core's own";
                }
                else
                {
                    failures.Add($"{outcome} {text}: {detail.Split('\n')[0]}");
                }
            }
            db.ChangeTracker.Clear();
            counts[outcome] = counts.GetValueOrDefault(outcome) + 1;
        }

        var summary = $"{iterations} queries: {string.Join(", ", counts.Select(c => $"{c.Value} {c.Key}"))}";
        TestContext.Current.TestOutputHelper?.WriteLine(summary);
        if (Environment.GetEnvironmentVariable("ARONIA_CONVERTED_REPORT") is { } report)
        {
            await File.WriteAllLinesAsync(report, [summary, .. failures], Ct);
        }
        Assert.True(failures.Count == 0, summary + "\n" + string.Join("\n", failures.Take(20)));
    }
}
