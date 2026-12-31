namespace NetEvolve.FrameShift.Execution.Tests.Unit;

/// <summary>
/// The sources <see cref="MutantSchemataBuilderTests" /> mutates. <see cref="Subject" /> is mutated,
/// <see cref="Probe" /> is not: it only observes what the subject does.
/// </summary>
internal static class SchemataFixture
{
    public const string Subject = """""
        #nullable enable
        namespace Fixture;

        using System;
        using System.Collections.Generic;
        using System.Globalization;
        using System.Linq;
        using System.Linq.Expressions;
        using System.Runtime.CompilerServices;
        using System.Text.RegularExpressions;
        using System.Threading.Tasks;

        public struct Counter
        {
            public int Value;

            public int Increment() => ++Value;
        }

        public struct Bag
        {
            public int Calls;

            public List<int>.Enumerator GetEnumerator()
            {
                Calls++;
                return new List<int>().GetEnumerator();
            }

            public TaskAwaiter GetAwaiter()
            {
                Calls++;
                return Task.CompletedTask.GetAwaiter();
            }
        }

        public sealed class MarkAttribute : Attribute
        {
            public MarkAttribute([CallerLineNumber] int line = 0) => Line = line;

            public int Line { get; }
        }

        public ref struct Scope
        {
            public void Dispose([CallerLineNumber] int line = 0) => Subject.Last = line;
        }

        public static class Extensions
        {
            public static string Echo(this int value, [CallerArgumentExpression(nameof(value))] string text = "") => text + value;
        }

        public static class Subject
        {
            public const int Limit = 1 + 2;
            public static readonly int StaticSum = Seed(2) + 3;
            private static int _slot = 7;
            private static Counter _counter;

            static Subject() => _slot += 1;

            private static int Seed(int value) => value * 10;

            public static int Nested(int a, int b, int c) => (a + b) * c - a / (b + 1);
            public static int Assignments(int a) { a += 3; a -= 1; a *= 2; a /= 3; a %= 5; return a; }
            public static int Bits(int a, int b) { var r = (a & b) | (a ^ 3); r &= 7; r |= 8; r ^= 2; r <<= 1; r >>= 1; return r << 2 >> 1; }
            public static bool Relations(int a, int b) => a < b || (a <= b && a > 0) || b >= 10;
            public static bool Equality(int a, int b) => a == b != false;
            public static bool Logic(bool a, bool b) => (a && !b) || (a ^ b) | (a & b);
            public static bool? Maybe(int a) => a > 0 ? true : null;
            public static int? MaybeNumber() { int? value = 5; return value; }
            public static string Text(string? value) => value ?? "fallback";
            public static string Keep(string? value) { value ??= "assigned"; return value; }
            public static int Unary(int a) => -a + ~a;
            public static int Steps(int a) { a++; a--; ++a; var b = a++; return b + --a; }
            public static int Checked(int a) => checked(a * 1000000);
            public static int Unchecked(int a) { var r = 0; unchecked { r = a * 1000000; } return r; }
            public static bool Compare(string a) => a.Equals("A", StringComparison.Ordinal);
            public static int Comparer() => new HashSet<string>(StringComparer.Ordinal) { "a", "A" }.Count;
            public static string Culture(double d) => d.ToString(CultureInfo.InvariantCulture);
            public static string Cases(string a) => a.ToUpperInvariant() + a.ToLowerInvariant();
            public static bool Strings(string a) => a.StartsWith("x") || string.IsNullOrEmpty(a.Trim());
            public static bool Patterns(string a) =>
                Regex.IsMatch(a, @"^(\d+|b)*(x)?\.(?=c)c\1$") || Regex.IsMatch(a, "[a-c]{2,3}x?", RegexOptions.IgnoreCase);
            public static int Linq(int[] values) => values.Count(v => v > 1) + values.OrderBy(v => v).First() + (values.Any(v => v == 2) ? 1 : 0);
            public static double Maths(double d) => Math.Floor(d) + Math.Abs(d) + Math.Max(d, 1);
            public static int Initializers() => new[] { 1, 2 }.Length + new List<int> { 3 }.Count;
            public static int CollectionExpression() { int[] values = [1, 2]; return values.Length; }
            public static int Removal(int a) { var log = new List<int>(); foreach (var i in new[] { 1, 2, 3 }) { if (i == a) continue; if (i > a) break; log.Add(i); } if (a < 0) throw new InvalidOperationException(); return log.Count; }
            public static void Store(int[] target, int a) { if (a > 0) return; else target[0] = a; }
            public static int Precedence(int a, int b, int c) => a * (b + c);

            public static int Constants(int a) { const int Offset = 4 - 1; switch (a) { case 1 + 1: return Offset; default: return a + Limit; } }
            public static string Overload(byte value) => "byte " + value;
            public static string Overload(long value) => "long " + value;
            public static string ConstantOverload() => Overload(1 + 2);
            public static int Tree(int a) { Expression<Func<int, int>> tree = x => x + 1; return tree.Body.ToString().Length + tree.Compile()(a); }
            public static int Query(int a) => (from x in new[] { a }.AsQueryable() select x + 1).Expression.ToString().Length;
            public static ref int Slot(int[] values, int i) => ref values[i + 1];
            public static ref int Pick(bool first) => ref first ? ref _slot : ref _counter.Value;
            public static int Refs() { var values = new[] { 1, 2, 3 }; Slot(values, 0) += 10; Pick(1 > 0) += 1; return values[1] + _slot; }
            public static int Lambdas(int a) { Func<int, int> twice = x => x * 2; Func<int> captured = () => twice(a) + 1; return captured(); }
            public static int StaticValue() => StaticSum + _slot;
            public static int Span(int a) { ReadOnlySpan<char> text = "hello"; return text.Slice(a + 1).Length; }
            public static int Coalescing(Counter? a) { var fallback = new Counter { Value = 1 }; var r = (a ?? fallback).Increment(); return r * 100 + fallback.Value; }
            public static int Pattern(object o) => o is int n && n + 1 > 2 ? n : 0;
            public static int Out(string a) { int r; return int.TryParse(a, out r) && r > 0 ? r : -1; }
            public static int? Conditional(string? a) => a?.Trim().Length + 1;
            private static string Name(int value, [CallerArgumentExpression(nameof(value))] string text = "") => text + value;
            private static int Line([CallerLineNumber] int line = 0) => line;
            public static string Caller(int a) => Name(a + 1);
            public static string Receiver(int a) => (a + 1).Echo();
            public static int Enumerate() { Bag? none = null; var bag = new Bag(); foreach (var item in none ?? bag) { } return bag.Calls; }
            public static int Await() => AwaitAsync().GetAwaiter().GetResult();
            private static async Task<int> AwaitAsync() { Bag? none = null; var bag = new Bag(); await (none ?? bag); return bag.Calls; }
            public static int Last;
            public static string Verbatim() => @"a
        b";
            public static void Reject(int a)
            {
                if (a < -100)
                    throw new InvalidOperationException(
                        "too small");
            }
            private static int Read(Func<int> call) => call.Method.GetCustomAttributes(false).OfType<MarkAttribute>().Single().Line;
            public static int Marked(int a) => a +
                Read([Mark] () => 1);
            public static int Disposed(int a) => a + new Func<int>(() =>
            {
                using (new Scope()) { }
                return Last;
            })();
            public static int MultiLine(int a)
            {
                return a +
                    Line();
            }
            public static int Lines(int a)
            {
                var x = a +
                    // comment
                    1;
                return x + Line();
            }
            // Line numbers are observed up to here; a mutant removing lines below shifts none of them.
            public static string RawCaller(int a) => a > 0 ? Line() + """
                x
                """ : "none";
            public static string Raw(bool a) => a
                ? """
                    first "quoted" {brace} \n
                      second
                    """
                : """
                    third
                    fourth
                    """;
            public static string RawHoles(int a) => a > 0
                ? $$"""
                    {literal} {{a + 1,4}}
                      {{(a > 1 ? $"""
                        inner {a}
                        """ : "none")}} {{a:D3}}
                    """
                : $$"""
                    {escaped} {{a}}
                    end
                    """;
            public static string Branches(bool a) => a ? @"one ""two""
        three" : "";
            public static int Collections(int a) { IReadOnlyList<int> list = [a, a + 1]; int[] none = []; return Sum([a, 2]) * 100 + list.Count + none.Length; }
            private static int Sum(IEnumerable<int> values) => values.Sum();
            private static int Sum(object values) => -1;
            public static int Chains(string? a, string? b) => (a?.Trim().Length ?? b?.Length ?? 7) + (a?.Length > 1 && b?[0] == 'x' ? 1 : 0);
            public static int Scoped(int a)
            {
                var sum = 0;
                new[] { a, -a }.ToList().ForEach(x => { if (x > 0 && int.TryParse(x.ToString(), out var parsed)) { sum += parsed; } });
                return sum + (new object[] { a }.Any(o => o is int n && n > 1) ? 10 : 20);
            }
            public static int Tuples(bool a) { var t = a ? (1, "x") : (2, "y"); return t.Item1 + t.Item2.Length; }
        }
        """"";

    public const string Probe = """
        namespace Fixture;

        using System;
        using System.Collections;
        using System.Linq;

        public static class Probe
        {
            private static string Try(Func<object> call)
            {
                try
                {
                    var value = call();
                    return value is IEnumerable items and not string ? string.Join(",", items.Cast<object>()) : value?.ToString() ?? "null";
                }
                catch (Exception exception)
                {
                    return exception.GetType().Name;
                }
            }

            public static string Run() => string.Join(";",
                Try(() => Subject.Nested(7, 2, 3)), Try(() => Subject.Assignments(9)), Try(() => Subject.Bits(6, 5)),
                Try(() => Subject.Relations(1, 2)), Try(() => Subject.Relations(2, 2)), Try(() => Subject.Relations(3, 1)),
                Try(() => Subject.Equality(1, 1)), Try(() => Subject.Logic(true, false)), Try(() => Subject.Logic(true, true)),
                Try(() => Subject.Maybe(1)), Try(() => Subject.Maybe(0)), Try(() => Subject.MaybeNumber()),
                Try(() => Subject.Text(null)), Try(() => Subject.Keep(null)), Try(() => Subject.Unary(4)), Try(() => Subject.Steps(5)),
                Try(() => Subject.Checked(5000)), Try(() => Subject.Unchecked(5000)), Try(() => Subject.Compare("a")),
                Try(() => Subject.Comparer()), Try(() => Subject.Culture(1.5)), Try(() => Subject.Cases("aB")),
                Try(() => Subject.Strings(" x")), Try(() => Subject.Strings("  ")), Try(() => Subject.Patterns("1.c1")),
                Try(() => Subject.Patterns("ABx")), Try(() => Subject.Linq(new[] { 3, 1, 2 })), Try(() => Subject.Maths(-1.5)),
                Try(() => Subject.Initializers()), Try(() => Subject.CollectionExpression()), Try(() => Subject.Removal(2)),
                Try(() => Subject.Removal(-1)), Try(() => { var t = new[] { 9 }; Subject.Store(t, 1); Subject.Store(t, -1); return t; }),
                Try(() => Subject.Precedence(2, 3, 4)), Try(() => Subject.Constants(2)), Try(() => Subject.Constants(5)),
                Try(() => Subject.ConstantOverload()), Try(() => Subject.Tree(3)), Try(() => Subject.Query(3)),
                Try(() => Subject.Refs()), Try(() => Subject.Lambdas(4)), Try(() => Subject.StaticValue()), Try(() => Subject.Span(1)),
                Try(() => Subject.Coalescing(null)), Try(() => Subject.Coalescing(new Counter { Value = 5 })),
                Try(() => Subject.Pattern(4)), Try(() => Subject.Out("3")), Try(() => Subject.Conditional(" a ")),
                Try(() => Subject.Caller(1)), Try(() => Subject.Receiver(1)), Try(() => Subject.MultiLine(1)), Try(() => Subject.Enumerate()), Try(() => Subject.Await()), Try(() => Subject.Lines(1)),
                Try(() => Subject.Marked(0)), Try(() => Subject.Disposed(0)),
                Try(() => Subject.Raw(true)), Try(() => Subject.Raw(false)), Try(() => Subject.RawHoles(2)), Try(() => Subject.RawHoles(-2)),
                Try(() => Subject.Branches(true)), Try(() => Subject.Collections(3)), Try(() => Subject.Chains(null, "x")),
                Try(() => Subject.Chains(" ab", "xy")), Try(() => Subject.Chains(null, null)), Try(() => Subject.Scoped(5)),
                Try(() => Subject.Scoped(-1)), Try(() => Subject.Tuples(true)), Try(() => Subject.Tuples(false)), Try(() => Subject.RawCaller(1)));
        }
        """;
}
