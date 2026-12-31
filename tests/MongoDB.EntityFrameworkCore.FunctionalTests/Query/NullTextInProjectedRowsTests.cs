/* Copyright 2023-present MongoDB Inc.
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 * http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

using System.Linq.Expressions;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// #593: a last <c>Select</c> over the rows of a <c>GroupBy</c>, a <c>Distinct</c> or a set operation is evaluated by the client. A member of a null text in it is null, or throws
/// if its type can't be null, as where the server evaluates the same <c>Select</c>.
/// </summary>
public class NullTextInProjectedRowsTests(NullTextInProjectedRowsTests.Fixture fixture) : IClassFixture<NullTextInProjectedRowsTests.Fixture>
{
    public class Order
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public int? Score { get; set; }
    }

    // The members of the rows. The selectors are written over it, and rewritten for the type that the rows have.
    public class Row
    {
        public string Name { get; set; } = "";
        public int? Score { get; set; }
    }

    public class Target
    {
        public string? Text { get; set; }
        public int? Length { get; set; }
    }

    public record Pair(string? Text, int? Length);

    public class Money(string text)
    {
        public string Text { get; } = text;
        public static implicit operator Money(int value) => new("m" + value);
    }

    public static string Describe(string? text) => text ?? "none";
    public static int Twice(int value) => 2 * value;
    public static int TwiceOf(in int value) => 2 * value;
    public static string TextOf(Money money) => money.Text;

    private static readonly string[] Sources = ["Select", "Distinct", "GroupBy", "GroupBy key", "Concat", "Distinct of values"];

    // The answers for the names "ann" and null, with the scores 1 and null.
    private static readonly Dictionary<string, (LambdaExpression Selector, string Ann, string Null)> Selectors = new()
    {
        ["length"] = (Of(x => (int?)x.Name.Length), "3", "null"),
        ["length, computed"] = (Of(x => (int?)x.Name.Length + 1), "4", "null"),
        ["length, cast"] = (Of(x => (long?)x.Name.Length), "3", "null"),
        ["length, coalesced"] = (Of(x => (int?)x.Name.Length ?? -1), "3", "-1"),
        ["length, member"] = (Of(x => new { L = (int?)x.Name.Length }), "{\"L\":3}", "{\"L\":null}"),
        ["length, nested member"] = (Of(x => new { N = new { L = (int?)x.Name.Length } }), "{\"N\":{\"L\":3}}", "{\"N\":{\"L\":null}}"),
        ["length, compared"] = (Of(x => x.Name.Length > 2), "true", "false"),
        ["length, less"] = (Of(x => x.Name.Length < 5), "true", "false"),
        ["length, not equal"] = (Of(x => x.Name.Length != 3), "false", "true"),
        ["length, negated"] = (Of(x => !(x.Name.Length > 2)), "false", "true"),
        ["length, Math"] = (Of(x => (int?)Math.Max(x.Name.Length, 2)), "3", "null"),
        ["length, tested"] = (Of(x => x.Name == null ? 0 : x.Name.Length), "3", "0"),
        ["length beside a number"] = (Of(x => x.Name.Length == 3 && x.Score == 1), "true", "false"),
        ["ToUpper"] = (Of(x => x.Name.ToUpper()), "\"ANN\"", "null"),
        ["ToUpper, Substring"] = (Of(x => x.Name.ToUpper().Substring(0, 1)), "\"A\"", "null"),
        ["Trim"] = (Of(x => x.Name.Trim()), "\"ann\"", "null"),
        ["Trim, concatenated"] = (Of(x => x.Name.Trim() + "x"), "\"annx\"", "\"x\""),
        ["Trim, coalesced"] = (Of(x => x.Name.Trim() ?? "none"), "\"ann\"", "\"none\""),
        ["Replace"] = (Of(x => x.Name.Replace("a", "b")), "\"bnn\"", "null"),
        ["IndexOf"] = (Of(x => (int?)x.Name.IndexOf("n")), "1", "null"),
        ["character"] = (Of(x => (char?)x.Name[0]), "\"a\"", "null"),
        ["StartsWith"] = (Of(x => x.Name.StartsWith("a")), "true", "false"),
        ["StartsWith, negated"] = (Of(x => !x.Name.StartsWith("a")), "false", "true"),
        ["StartsWith, conditional"] = (Of(x => x.Name.StartsWith("a") ? 1 : 2), "1", "2"),
        ["Equals"] = (Of(x => x.Name.Equals("ann")), "true", "false"),
        ["CompareTo"] = (Of(x => x.Name.CompareTo("b")), "-1", "-1"),
        ["method"] = (Of(x => Describe(x.Name)), "\"ann\"", "\"none\""),
        ["method over Trim"] = (Of(x => Describe(x.Name.Trim())), "\"ann\"", "\"none\""),
        ["object"] = (Of(x => new Target { Text = x.Name.Trim(), Length = (int?)x.Name.Length }), "{\"Text\":\"ann\",\"Length\":3}", "{\"Text\":null,\"Length\":null}"),
        ["record"] = (Of(x => new Pair(x.Name.ToLower(), (int?)x.Name.Length)), "{\"Text\":\"ann\",\"Length\":3}", "{\"Text\":null,\"Length\":null}"),
        ["array"] = (Of(x => new[] { x.Name.Trim() }), "[\"ann\"]", "[null]"),
        ["number"] = (Of(x => new { P = x.Score + 1, H = x.Score.HasValue, D = x.Score ?? 7 }), "{\"P\":2,\"H\":true,\"D\":1}", "{\"P\":null,\"H\":false,\"D\":7}"),
    };

    // A null that is left for a type that can't be null.
    private static readonly Dictionary<string, LambdaExpression> Throwing = new()
    {
        ["length"] = Of(x => x.Name.Length),
        ["length, computed"] = Of(x => x.Name.Length + 1),
        ["length, member"] = Of(x => new { L = x.Name.Length }),
        ["length, boxed"] = Of(x => (object)x.Name.Length),
        ["length, boxed in an array"] = Of(x => new object[] { x.Name.Length }),
        ["length, method"] = Of(x => Twice(x.Name.Length)),
        ["length, method, nullable"] = Of(x => (int?)Twice(x.Name.Length)),
        ["length, Math"] = Of(x => Math.Max(x.Name.Length, 2)),
        ["IndexOf"] = Of(x => x.Name.IndexOf("n")),
        ["character"] = Of(x => x.Name[0]),
        ["number"] = Of(x => x.Score!.Value),
    };

    public static TheoryData<string, string> Answers()
        => new(from source in Sources from name in Selectors.Keys where !name.Contains("number") || source != "Distinct of values" select (source, name));

    public static TheoryData<string, string> Throws()
        => new(from source in Sources from name in Throwing.Keys where !name.Contains("number") || source != "Distinct of values" select (source, name));

    [Theory, MemberData(nameof(Answers))]
    public void Member_of_a_null_text(string source, string name)
    {
        var (selector, ann, none) = Selectors[name];
        Assert.Equal(new[] { ann, none }.Order(StringComparer.Ordinal), Run(source, selector));
    }

    [Theory, MemberData(nameof(Throws))]
    public void Null_for_a_type_that_cannot_be_null_throws(string source, string name)
        => Assert.IsType<InvalidOperationException>(Record.Exception(() => Run(source, Throwing[name])));

    [Fact]
    public void Operator_that_cannot_be_lifted_and_parameter_by_reference()
    {
        using var db = fixture.CreateContext();
        var names = db.Orders.Where(o => o.Name != null).Select(o => o.Name!).Distinct();

        Assert.Equal(["m3"], names.Select(x => TextOf(x.Length)).ToList());
        Assert.Equal([6], names.Select(x => TwiceOf(x.Length)).ToList());
        Assert.Throws<InvalidOperationException>(() => db.Orders.Select(o => o.Name!).Distinct().Select(x => TextOf(x.Length)).ToList());
    }

    [Fact]
    public void Captured_values_are_read_for_each_execution()
    {
        using var db = fixture.CreateContext();

        foreach (var (start, added, expected) in new (string, int, string)[] { ("a", 1, "False - | True 4"), ("b", 2, "False - | False 5") })
        {
            var rows = db.Orders.GroupBy(o => o.Name!).Select(g => g.Key).Select(x => new { S = x.StartsWith(start), L = (int?)x.Length + added }).ToList();
            Assert.Equal(expected, string.Join(" | ", rows.Select(r => $"{r.S} {r.L?.ToString() ?? "-"}").Order(StringComparer.Ordinal)));
        }
    }

    [Fact]
    public void Paging_and_First_after_the_Select()
    {
        using var db = fixture.CreateContext();
        var names = db.Orders.Select(o => o.Name!).Distinct().OrderBy(x => x);

        Assert.Null(names.Select(x => (int?)x.Length).First());
        Assert.Equal(["ANN"], names.Select(x => x.ToUpper()).Skip(1).ToList());
    }

    private static LambdaExpression Of<T>(Expression<Func<Row, T>> selector) => selector;

    private List<string> Run(string source, LambdaExpression selector)
    {
        using var db = fixture.CreateContext();
        var orders = db.Orders;
        return source switch
        {
            // Evaluated by the server.
            "Select" => Rows(orders.Select(o => new { Name = o.Name!, o.Score })),
            "Distinct" => Rows(orders.Select(o => new { Name = o.Name!, o.Score }).Distinct()),
            "GroupBy" => Rows(orders.GroupBy(o => new { Name = o.Name!, o.Score }).Select(g => new { g.Key.Name, g.Key.Score, Count = g.Count() })),
            "GroupBy key" => Rows(orders.GroupBy(o => new { Name = o.Name!, o.Score }).Select(g => g.Key)),
            "Concat" => Rows(orders.Where(o => o.Id == 1).Select(o => new { Name = o.Name!, o.Score }).Concat(orders.Where(o => o.Id != 1).Select(o => new { Name = o.Name!, o.Score }))),
            _ => Rows(orders.Select(o => o.Name!).Distinct())
        };

        List<string> Rows<T>(IQueryable<T> rows)
        {
            var row = Expression.Parameter(typeof(T), "x");
            var body = new MemberReplacer(selector.Parameters[0], row).Visit(selector.Body);
            var query = rows.Provider.CreateQuery(
                Expression.Call(typeof(Queryable), nameof(Queryable.Select), [typeof(T), body.Type], rows.Expression, Expression.Quote(Expression.Lambda(body, row))));
            return ((System.Collections.IEnumerable)query).Cast<object?>().Select(r => JsonSerializer.Serialize(r)).Order(StringComparer.Ordinal).ToList();
        }
    }

    // `x.Name` over the type of the rows, or the row itself if it is the name.
    private sealed class MemberReplacer(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitMember(MemberExpression node)
            => node.Expression != from ? base.VisitMember(node) : to.Type == typeof(string) ? to : Expression.Property(to, node.Member.Name);
    }

    public class Fixture : TemporaryDatabaseFixture
    {
        private bool _seeded;

        public OrderContext CreateContext()
        {
            var db = new OrderContext(
                new DbContextOptionsBuilder<OrderContext>()
                    .UseMongoDB(Client, MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(MongoQueryProvider.NativeOnly)).Options);
            if (!_seeded)
            {
                db.AddRange(new Order { Id = 1, Name = "ann", Score = 1 }, new Order { Id = 2 });
                db.SaveChanges();
                _seeded = true;
            }

            return db;
        }
    }

    public class OrderContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Order> Orders => Set<Order>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Order>().ToCollection("orders").Property(o => o.Id).ValueGeneratedNever();
    }
}
