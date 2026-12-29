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

using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// Which objects can be a <c>GroupBy</c> key by their contents (<see cref="GroupByWholeObjectTests"/>), and what a derived type or another storage of a member
/// does to one. The documents are written by EF.
/// </summary>
public class GroupByWholeObjectModelTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    // A key says which object it is, whatever it contains, also when the object is inside the one that is grouped.
    private static readonly Dictionary<string, Func<IQueryable<Order>, IQueryable<object>>> Refused = new()
    {
        ["key"] = q => q.GroupBy(o => o.Keyed).Select(g => new { g.Key.Text, N = g.Count() }),
        ["key, count"] = q => q.GroupBy(o => o.Keyed).Select(g => (object)g.Count()),
        ["key, composite"] = q => q.GroupBy(o => new { o.Keyed, o.Rank }).Select(g => new { g.Key.Rank, N = g.Count() }),
        ["key, constructor"] = q => q.GroupBy(o => new Pair(o.Keyed, o.Rank)).Select(g => new { g.Key.Rank, N = g.Count() }),
        ["key, initializer"] = q => q.GroupBy(o => new Holder { Value = o.Keyed }).Select(g => new { N = g.Count() }),
        ["composite key"] = q => q.GroupBy(o => o.TwoKeys).Select(g => new { g.Key.Text, N = g.Count() }),
        ["shadow key"] = q => q.GroupBy(o => o.ShadowKeyed).Select(g => new { g.Key.Value, N = g.Count() }),
        ["key of a nested object"] = q => q.GroupBy(o => o.Outer).Select(g => new { g.Key.W, N = g.Count() }),
        ["key of a nested list"] = q => q.GroupBy(o => o.OuterList).Select(g => new { g.Key.W, N = g.Count() }),
        ["entity"] = q => q.GroupBy(o => o).Select(g => new { g.Key.Rank, N = g.Count() }),
        ["entity, composite"] = q => q.GroupBy(o => new { o, o.Rank }).Select(g => new { g.Key.Rank, N = g.Count() }),
        ["related entity"] = q => q.GroupBy(o => o.Customer).Select(g => new { g.Key.Name, N = g.Count() }),
        ["related entity, composite"] = q => q.GroupBy(o => new { o.Customer, o.Rank }).Select(g => new { g.Key.Rank, N = g.Count() })
    };

    public static TheoryData<string> RefusedKeys => new(Refused.Keys);

    [Theory, MemberData(nameof(RefusedKeys))]
    public void An_object_with_an_identity_is_no_key(string name)
    {
        using var db = Create();
        Assert.Throws<NativeTranslationNotSupportedException>(() => Refused[name](db.Orders.AsNoTracking()).ToList());
    }

    // Without a key of its own, whatever is inside.
    [Fact]
    public void Objects_and_lists_inside_are_compared_too()
    {
        using var db = Create();
        Assert.Equal(["1 2", "1 1"], db.Orders.GroupBy(o => o.Plain).OrderByDescending(g => g.Count()).Select(g => new { g.Key.W, N = g.Count() }).AsEnumerable().Select(r => $"{r.W} {r.N}"));
    }

    // The foreign key to the owner says whose object it is, not what it contains.
    [Fact]
    public void A_distinct_leaves_out_the_foreign_key_to_the_owner()
    {
        using var db = Create();
        Assert.Equal(2, db.Orders.AsNoTracking().Select(o => new { o.Outer }).Distinct().ToList().Count);
        Assert.Equal(2, db.Orders.AsNoTracking().Select(o => new { o.OuterList }).Distinct().ToList().Count);
    }

    [Fact]
    public void An_object_of_a_derived_type_is_missing_from_the_rows_of_others()
    {
        using var db = Create();
        var animals = db.Animals.AsNoTracking();

        Assert.Equal(["- 1", "3 2"], Rows(animals.GroupBy(a => ((Dog)a).Collar).Select(g => new { X = g.Key == null ? "-" : "" + g.Key.W, N = g.Count() }).AsEnumerable().Select(r => $"{r.X} {r.N}")));
        Assert.Equal(["- 1", "4 2"], Rows(animals.GroupBy(a => ((Dog)a).Tag).Select(g => new { X = g.Key == null ? "-" : "" + g.Key.W, N = g.Count() }).AsEnumerable().Select(r => $"{r.X} {r.N}")));

        // Not a group with a 0.
        Throws(() => animals.GroupBy(a => ((Dog)a).Collar).Select(g => new { g.Key.W, N = g.Count() }).ToList());
        Throws(() => animals.GroupBy(a => ((Dog)a).Tag).Select(g => new { g.Key.W, N = g.Count() }).ToList());
        Throws(() => animals.GroupBy(a => new { ((Dog)a).Collar, a.Id }).Select(g => new { g.Key.Collar.W }).ToList());
        Throws(() => db.Orders.Join(db.Animals, o => o.Id, a => a.Id, (o, a) => new { o, a }).GroupBy(r => ((Dog)r.a).Collar).Select(g => new { g.Key.W, N = g.Count() }).ToList());

        static void Throws(Action action)
            => Assert.DoesNotContain("translated", Assert.Throws<InvalidOperationException>(action).Message);
    }

    // Every row of a set operation is read as the first operand stores it.
    [Fact]
    public void A_set_operation_needs_members_that_are_stored_alike()
    {
        using var db = Create();
        var orders = db.Orders.AsNoTracking();
        var texts = orders.GroupBy(o => o.AsText).Select(g => new { g.Key.Kind });
        var numbers = orders.GroupBy(o => o.AsNumber).Select(g => new { g.Key.Kind });

        Refuses(texts.Concat(numbers));
        Refuses(numbers.Concat(texts));
        Refuses(texts.Union(numbers));
        Refuses(texts.Concat(orders.Select(o => new { o.AsNumber.Kind })));
        Refuses(orders.Select(o => new { o.AsNumber.Kind }).Concat(texts));

        Assert.Equal(["Big", "Big", "Small", "Small"], Rows(texts.Concat(texts).AsEnumerable().Select(r => r.Kind.ToString())));
        Assert.Equal(["Big", "Small"], Rows(texts.Union(orders.Select(o => new { o.AsText.Kind })).AsEnumerable().Select(r => r.Kind.ToString())));
        Assert.Equal(["Big", "Small"], Rows(numbers.Union(numbers).AsEnumerable().Select(r => r.Kind.ToString())));

        static void Refuses<T>(IQueryable<T> query)
            => Assert.Throws<NativeTranslationNotSupportedException>(() => query.ToList());
    }

    [Fact]
    public void A_date_of_the_key_has_the_kind_of_its_property()
    {
        using var db = Create();
        var date = Assert.Single(db.Orders.GroupBy(o => o.Stamp).Select(g => new { g.Key.At, N = g.Count() }).ToList());
        Assert.Equal((new DateTime(2020, 7, 1, 10, 0, 0, DateTimeKind.Utc).ToLocalTime(), DateTimeKind.Local, 3), (date.At, date.At.Kind, date.N));
    }

    [Fact]
    public void Records_can_be_the_key()
    {
        using var db = Create();
        Assert.Equal(
            ["1.5 e 2", "2.5 e 1"],
            Rows(db.Orders.GroupBy(o => o.Price).Select(g => new { g.Key.Amount, g.Key.Currency, N = g.Count() }).AsEnumerable()
                .Select(r => FormattableString.Invariant($"{r.Amount} {r.Currency} {r.N}"))));
    }

    private static IEnumerable<string> Rows(IEnumerable<string> rows) => rows.Order(StringComparer.Ordinal);

    private Db Create([CallerMemberName] string name = "")
    {
        name += Guid.NewGuid().ToString("N");
        for (var i = 1; i <= 3; i++)
        {
            // Equal keys can't be tracked together.
            using var db = new Db(database, name);
            var same = i < 3 ? 1 : 2;
            db.Add(
                new Order
                {
                    Id = i,
                    Rank = 1,
                    Keyed = new() { Code = "k", Text = "t" },
                    TwoKeys = new() { Code = "k", Part = 1, Text = "t" },
                    ShadowKeyed = new() { Value = "t" },
                    Outer = new() { W = 1, Inner = new() { Code = "c" + same, Text = "t" } },
                    OuterList = new() { W = 1, Items = [new() { Code = "c" + same, Text = "t" }] },
                    Plain = new() { W = 1, Inner = new() { Value = "t" }, Items = [new() { Value = "a" }, new() { Value = "b" + same }] },
                    AsText = new() { Kind = same == 1 ? Kind.Big : Kind.Small },
                    AsNumber = new() { Kind = same == 1 ? Kind.Big : Kind.Small },
                    Stamp = new() { At = new DateTime(2020, 7, 1, 10, 0, 0, DateTimeKind.Utc).ToLocalTime() },
                    Price = new(same + 0.5m, "e"),
                    Customer = new Customer { Id = i, Name = "n" }
                });
            db.SaveChanges();
        }

        using (var db = new Db(database, name))
        {
            db.AddRange(
                new Dog { Id = 1, Collar = new() { W = 3 }, Tag = new() { W = 4 } }, new Dog { Id = 2, Collar = new() { W = 3 }, Tag = new() { W = 4 } },
                new Cat { Id = 3 });
            db.SaveChanges();
        }

        return new Db(database, name);
    }

    public enum Kind { Big, Small }

    public record Money(decimal Amount, string Currency);

    public record Pair(Keyed Value, int Rank);

    public class Holder
    {
        public Keyed Value { get; set; } = null!;
    }

    public class Order
    {
        public int Id { get; set; }
        public int Rank { get; set; }
        public Keyed Keyed { get; set; } = null!;
        public TwoKeys TwoKeys { get; set; } = null!;
        public Text ShadowKeyed { get; set; } = null!;
        public Outer Outer { get; set; } = null!;
        public OuterList OuterList { get; set; } = null!;
        public Plain Plain { get; set; } = null!;
        public Kinded AsText { get; set; } = null!;
        public Kinded AsNumber { get; set; } = null!;
        public Stamp Stamp { get; set; } = null!;
        public Money Price { get; set; } = null!;
        public Customer Customer { get; set; } = null!;
    }

    public class Customer
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
    }

    public class Keyed
    {
        public string Code { get; set; } = "";
        public string Text { get; set; } = "";
    }

    public class TwoKeys
    {
        public string Code { get; set; } = "";
        public int Part { get; set; }
        public string Text { get; set; } = "";
    }

    public class Text
    {
        public string Value { get; set; } = "";
    }

    public class Outer
    {
        public int W { get; set; }
        public Keyed Inner { get; set; } = null!;
    }

    public class OuterList
    {
        public int W { get; set; }
        public List<Keyed> Items { get; set; } = [];
    }

    public class Plain
    {
        public int W { get; set; }
        public Text Inner { get; set; } = null!;
        public List<Text> Items { get; set; } = [];
    }

    public class Kinded
    {
        public Kind Kind { get; set; }
    }

    public class Stamp
    {
        public DateTime At { get; set; }
    }

    public abstract class Animal
    {
        public int Id { get; set; }
    }

    public class Cat : Animal;

    public class Dog : Animal
    {
        public Collar Collar { get; set; } = null!;
        public Collar Tag { get; set; } = null!;
    }

    public class Collar
    {
        public int W { get; set; }
    }

    private sealed class Db(TemporaryDatabaseFixture fixture, string collection) : DbContext
    {
        public DbSet<Order> Orders { get; set; } = null!;
        public DbSet<Animal> Animals { get; set; } = null!;

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
            => optionsBuilder
                .UseMongoDB(
                    fixture.Client, fixture.MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(MongoQueryProvider.NativeOnly))
                .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, IgnoreCacheKeyFactory>()
                .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Order>(b =>
            {
                b.ToCollection(collection);
                b.Property(o => o.Id).ValueGeneratedNever();
                b.OwnsOne(o => o.Keyed, k => k.HasKey(x => x.Code));
                b.OwnsOne(o => o.TwoKeys, k => k.HasKey(x => new { x.Code, x.Part }));
                b.OwnsOne(o => o.ShadowKeyed, k =>
                {
                    k.Property<Guid>("Key");
                    k.HasKey("Key");
                });
                b.OwnsOne(o => o.Outer, k => k.OwnsOne(x => x.Inner, i => i.HasKey(x => x.Code)));
                b.OwnsOne(o => o.OuterList, k => k.OwnsMany(x => x.Items, i => i.HasKey(x => x.Code)));
                b.OwnsOne(o => o.Plain, k =>
                {
                    k.OwnsOne(x => x.Inner);
                    k.OwnsMany(x => x.Items);
                });
                b.OwnsOne(o => o.AsText, k => k.Property(x => x.Kind).HasConversion<string>());
                b.OwnsOne(o => o.AsNumber);
                b.OwnsOne(o => o.Stamp, k => k.Property(x => x.At).HasDateTimeKind(DateTimeKind.Local));
                b.OwnsOne(o => o.Price);
            });
            modelBuilder.Entity<Customer>(b =>
            {
                b.ToCollection(collection + "c");
                b.Property(c => c.Id).ValueGeneratedNever();
            });
            modelBuilder.Entity<Animal>(b =>
            {
                b.ToCollection(collection + "a");
                b.Property(a => a.Id).ValueGeneratedNever();
            });
            modelBuilder.Entity<Cat>();
            modelBuilder.Entity<Dog>(b =>
            {
                b.OwnsOne(d => d.Collar);
                b.Navigation(d => d.Collar).IsRequired();
                b.ComplexProperty(d => d.Tag);
            });
        }
    }
}
