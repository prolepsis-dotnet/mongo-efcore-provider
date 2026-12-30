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

using System.ComponentModel.DataAnnotations.Schema;
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Infrastructure;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A <c>GroupBy</c> with several values in the key, one of which is in an optional object that some documents don't have. The server leaves a missing value
/// out of a composite <c>_id</c>. Reading it gives the default of its type, as it does without a <c>GroupBy</c> and with that value as the only key (#516).
/// </summary>
public class GroupByMissingValueTests(GroupByMissingValueTests.Fixture fixture) : IClassFixture<GroupByMissingValueTests.Fixture>
{
    private static readonly Dictionary<string, Func<IQueryable<Order>, IEnumerable<object?>>> Queries = new()
    {
        ["Int"] = q => q.GroupBy(o => new { o.Info!.W, o.Kind }).Select(g => new { g.Key.W, g.Key.Kind, N = g.Count() }),
        ["Int_alone"] = q => q.GroupBy(o => new { o.Info!.W }).Select(g => new { g.Key.W, N = g.Count() }),
        ["Int_as_a_bare_result"] = q => q.GroupBy(o => new { o.Info!.W, o.Kind }).Select(g => g.Key.W).AsEnumerable().Cast<object?>(),
        ["Int_as_long"] = q => q.GroupBy(o => new { o.Info!.W, o.Kind }).Select(g => new { W = (long)g.Key.W, N = g.Count() }),
        ["Int_as_nullable"] = q => q.GroupBy(o => new { W = (int?)o.Info!.W, o.Kind }).Select(g => new { W = g.Key.W ?? 0, N = g.Count() }),
        ["Whole_key"] = q => q.GroupBy(o => new { o.Info!.W, o.Kind }).Select(g => new { g.Key, N = g.Count() }),
        ["Long"] = q => q.GroupBy(o => new { o.Info!.L, o.Kind }).Select(g => new { g.Key.L, N = g.Count() }),
        ["Double"] = q => q.GroupBy(o => new { o.Info!.D, o.Kind }).Select(g => new { g.Key.D, N = g.Count() }),
        ["Decimal"] = q => q.GroupBy(o => new { o.Info!.M, o.Kind }).Select(g => new { g.Key.M, N = g.Count() }),
        ["Bool"] = q => q.GroupBy(o => new { o.Info!.B, o.Kind }).Select(g => new { g.Key.B, N = g.Count() }),
        ["Date"] = q => q.GroupBy(o => new { o.Info!.At, o.Kind }).Select(g => new { g.Key.At, N = g.Count() }),
        ["Guid"] = q => q.GroupBy(o => new { o.Info!.G, o.Kind }).Select(g => new { g.Key.G, N = g.Count() }),
        ["Enum"] = q => q.GroupBy(o => new { o.Info!.Size, o.Kind }).Select(g => new { g.Key.Size, N = g.Count() }),
        ["Enum_stored_as_text"] = q => q.GroupBy(o => new { o.Info!.Named, o.Kind }).Select(g => new { g.Key.Named, N = g.Count() }),
        ["Int_stored_as_text"] = q => q.GroupBy(o => new { o.Info!.Text, o.Kind }).Select(g => new { g.Key.Text, N = g.Count() }),
        ["Enum_stored_as_text_as_the_key"] = q => q.GroupBy(o => o.Info!.Named).Select(g => new { g.Key, N = g.Count() }),
        ["Int_as_the_key"] = q => q.GroupBy(o => o.Info!.W).Select(g => new { g.Key, N = g.Count() }),
        ["Enum_stored_as_text_alone"] = q => q.GroupBy(o => new { o.Info!.Named }).Select(g => new { g.Key.Named, N = g.Count() }),
        ["Enum_stored_as_text_in_an_object_of_the_result"] = q => q.GroupBy(o => new { o.Info!.Named, o.Kind }).Select(g => new { P = new { g.Key.Named }, N = g.Count() }),
        ["Whole_key_with_an_enum_stored_as_text"] = q => q.GroupBy(o => new { o.Info!.Named, o.Info.W, o.Kind }).Select(g => new { g.Key, N = g.Count() }),
        ["Nullable_int"] = q => q.GroupBy(o => new { o.Info!.H, o.Kind }).Select(g => new { g.Key.H, N = g.Count() }),
        ["String"] = q => q.GroupBy(o => new { o.Info!.S, o.Kind }).Select(g => new { g.Key.S, N = g.Count() }),
        ["Nested_object"] = q => q.GroupBy(o => new { o.Info!.Place!.Lat, o.Kind }).Select(g => new { g.Key.Lat, N = g.Count() }),
        ["Inside_an_object_of_the_key"] = q => q.GroupBy(o => new { P = new { o.Info!.W }, o.Kind }).Select(g => new { g.Key.P.W, N = g.Count() }),
        ["In_an_object_of_the_result"] = q => q.GroupBy(o => new { o.Info!.W, o.Kind }).Select(g => new { P = new { g.Key.W }, N = g.Count() }),
        ["All_values_missing"] = q => q.GroupBy(o => new { o.Info!.W, o.Info.L }).Select(g => new { g.Key.W, g.Key.L, N = g.Count() }),
        ["With_an_aggregate"] = q => q.GroupBy(o => new { o.Info!.W, o.Kind }).Select(g => new { g.Key.W, Max = g.Max(o => o.Id) }),
        ["With_a_list"] = q => q.GroupBy(o => new { o.Info!.W, o.Kind }).Select(g => new { g.Key.W, Ids = g.OrderBy(o => o.Id).Select(o => o.Id).ToList() }),
        ["Paged"] = q => q.GroupBy(o => new { o.Info!.W, o.Kind }).OrderBy(g => g.Min(o => o.Id)).Select(g => new { g.Key.W, N = g.Count() }).Take(3),
        ["Sorted"] = q => q.GroupBy(o => new { o.Info!.W, o.Kind }).OrderBy(g => g.Key.W).ThenBy(g => g.Key.Kind).Select(g => new { g.Key.W, g.Key.Kind }),
        ["Result_selector"] = q => q.GroupBy(o => new { o.Info!.W, o.Kind }, (k, g) => new { k.W, N = g.Count() }),
        ["Distinct_after"] = q => q.GroupBy(o => new { o.Info!.W, o.Kind }).Select(g => new { g.Key.W, g.Key.Kind }).Distinct(),
        ["Distinct_after_a_single_value"] = q => q.GroupBy(o => o.Info!.W).Select(g => new { g.Key, N = g.Count() }).Distinct(),
        ["Computed_from_the_key"] = q => q.GroupBy(o => new { o.Info!.W, o.Kind }).Select(g => new { X = g.Key.W > 5 ? g.Key.W : -1, N = g.Count() }),
        ["Union_after"] = q => q.GroupBy(o => new { o.Info!.W, o.Kind }).Select(g => new { g.Key.W, g.Key.Kind })
            .Union(q.GroupBy(o => new { o.Info!.W, o.Kind }).Select(g => new { g.Key.W, g.Key.Kind })),
        ["GroupBy_after"] = q => q.GroupBy(o => new { o.Info!.W, o.Kind }).Select(g => new { g.Key.W, N = g.Count() }).GroupBy(r => r.W).Select(g => new { g.Key, N = g.Sum(r => r.N) }),
        ["Smallest"] = q => new object?[] { q.GroupBy(o => new { o.Info!.W, o.Kind }).Select(g => new { g.Key.W, g.Key.Kind }).Min(r => r.W) },
        ["Smallest_date"] = q => new object?[] { q.GroupBy(o => new { o.Info!.At, o.Kind }).Select(g => new { g.Key.At, g.Key.Kind }).Min(r => r.At) },
        ["Largest"] = q => new object?[] { q.GroupBy(o => new { o.Info!.W, o.Kind }).Select(g => new { g.Key.W, g.Key.Kind }).Max(r => r.W) },
        ["Smallest_of_the_missing"] = q => new object?[] { q.Where(o => o.Id == 3 || o.Id == 4).GroupBy(o => new { o.Info!.W, o.Kind }).Select(g => g.Key.W).Max() },
        ["Whole_key_of_a_second_GroupBy"] = q => q.GroupBy(o => new { o.Info!.W, o.Kind }).Select(g => new { g.Key.W, N = g.Count() })
            .GroupBy(r => new { r.W, r.N }).Select(g => new { g.Key, S = g.Sum(r => r.N) }),
        ["Second_operand_of_Concat"] = q => q.Select(o => new { W = o.Id, o.Kind })
            .Concat(q.GroupBy(o => new { o.Info!.W, o.Kind }).Select(g => new { g.Key.W, g.Key.Kind })),
        ["Second_operand_of_Union"] = q => q.Select(o => new { W = o.Id, o.Kind })
            .Union(q.GroupBy(o => new { o.Info!.W, o.Kind }).Select(g => new { g.Key.W, g.Key.Kind })),
        ["Whole_key_in_a_condition"] = q => q.GroupBy(o => new { o.Info!.W, o.Kind }).Select(g => new { K = g.Count() > 0 ? g.Key : null, N = g.Count() }),
        ["Chosen_by_a_condition"] = q => q.GroupBy(o => new { o.Info!.W, o.Kind }).Select(g => new { X = g.Key.Kind == "b" ? g.Key.W : -1 }),
        ["Chosen_by_a_condition_in_an_object"] = q => q.GroupBy(o => new { o.Info!.W, o.Kind }).Select(g => new { P = new { X = g.Key.Kind == "b" ? g.Key.W : -1 } }),
        ["After_a_join"] = q => q.Join(q, a => a.Id, b => b.Id, (a, b) => new { a, b }).GroupBy(r => new { r.a.Info!.W, r.b.Kind }).Select(g => new { g.Key.W, N = g.Count() }),
        ["Enum_stored_as_text_after_a_join"] = q => q.Join(q, a => a.Id, b => b.Id, (a, b) => new { a, b })
            .GroupBy(r => new { r.a.Info!.Named, r.b.Kind }).Select(g => new { g.Key.Named, P = new { g.Key.Named }, N = g.Count() }),
        ["In_an_object_of_a_list"] = q => q.GroupBy(o => o.Kind).Select(g => new { g.Key, L = g.OrderBy(o => o.Id).Select(o => new { o.Id, o.Info!.W, o.Info.Named, o.Info.Place!.Lat }).ToList() }),
        ["Enum_stored_as_text_in_a_second_GroupBy"] = q => q.GroupBy(o => new { o.Info!.Named, o.Kind }).Select(g => new { g.Key.Named, N = g.Count() })
            .GroupBy(r => new { r.Named, r.N }).Select(g => new { g.Key.Named, g.Key, S = g.Sum(r => r.N) }),
        ["Second_operand_of_Concat_after_a_constant"] = q => q.Select(o => new { W = 1, o.Kind })
            .Concat(q.GroupBy(o => new { o.Info!.W, o.Kind }).Select(g => new { g.Key.W, g.Key.Kind })),
        ["Second_operand_of_Concat_after_a_computed_value"] = q => q.Select(o => new { W = o.Id + 1, o.Kind })
            .Concat(q.GroupBy(o => new { o.Info!.W, o.Kind }).Select(g => new { g.Key.W, g.Key.Kind })),
        ["Complex_value_of_the_object"] = q => q.GroupBy(o => new { o.Info!.Spot.X, o.Info.Spot.Shade, o.Kind }).Select(g => new { g.Key.X, g.Key.Shade, N = g.Count() }),
        ["Complex_value_of_the_object_as_the_key"] = q => q.GroupBy(o => o.Info!.Spot.Shade).Select(g => new { g.Key, N = g.Count() }),
        ["Complex_value_of_the_object_in_a_list"] = q => q.GroupBy(o => o.Kind).Select(g => new { g.Key, L = g.OrderBy(o => o.Id).Select(o => new { o.Id, o.Info!.Spot.X, o.Info.Spot.Shade }).ToList() }),
        ["Second_select"] = q => q.GroupBy(o => new { o.Info!.W, o.Kind }).Select(g => new { g.Key.W, N = g.Count() }).Select(r => new { r.W })
    };

    public static TheoryData<string> Names => new(Queries.Keys);

    [Theory]
    [MemberData(nameof(Names))]
    public void Reads_the_default_for_a_value_that_is_not_there(string name)
    {
        using var db = fixture.Create();

        Assert.Equal(Text(Queries[name](Fixture.InMemory.AsQueryable())), Text(Queries[name](db.Orders.AsNoTracking())));
    }

    /// <summary>A row without an object of a joined entity has no value for a member of that object, and reading it throws, as in .NET.</summary>
    [Fact]
    public void Throws_for_a_value_that_an_object_of_a_joined_entity_does_not_have()
    {
        using var db = fixture.Create();
        var rows = db.Orders.Join(db.Orders, a => a.Id, b => b.Id, (a, b) => new { a, b });

        Assert.Throws<InvalidOperationException>(
            () => rows.GroupBy(r => new { r.b.Info!.W, r.a.Kind }).Select(g => new { g.Key.W, N = g.Count() }).ToList());
        Assert.Throws<InvalidOperationException>(
            () => rows.GroupBy(r => new { r.b.Info!.Named, r.a.Kind }).Select(g => new { g.Key.Named, N = g.Count() }).ToList());
    }

    [Fact]
    public void Does_not_read_a_default_for_the_items_of_a_list_after_a_join()
    {
        using var db = fixture.Create();
        var rows = db.Orders.Join(db.Orders, a => a.Id, b => b.Id, (a, b) => new { a, b });

        Assert.ThrowsAny<InvalidOperationException>(
            () => rows.GroupBy(r => r.a.Kind).Select(g => new { g.Key, L = g.Select(r => new { r.a.Id, r.b.Info!.W }).ToList() }).ToList());
    }

    [Fact]
    public void Throws_for_the_items_of_a_list_that_are_cast_to_another_type()
    {
        using var db = fixture.Create();

        Assert.Throws<InvalidOperationException>(
            () => db.Orders.GroupBy(o => o.Kind).Select(g => new { g.Key, L = g.Select(o => new { ((ExpressOrder)o).Extra!.W }).ToList() }).ToList());
    }

    private static string Text(IEnumerable<object?> rows)
        => string.Join("\n", rows.ToList().Select(r => JsonSerializer.Serialize(r)).Order(StringComparer.Ordinal));

    public enum Size { Small, Large }

    public enum Shade { Light, Dark }

    public class Order
    {
        public int Id { get; set; }
        public string Kind { get; set; } = "";
        public Info? Info { get; set; }
    }

    public class Info
    {
        public int W { get; set; }
        public long L { get; set; }
        public double D { get; set; }
        public decimal M { get; set; }
        public bool B { get; set; }
        public DateTime At { get; set; }
        public Guid G { get; set; }
        public Size Size { get; set; }
        public Size Named { get; set; }
        public int Text { get; set; }
        public int? H { get; set; }
        public string? S { get; set; }
        public Place? Place { get; set; }
        public Spot Spot { get; set; } = new();
    }

    // Found by its attribute: an owned type's builder can't configure a complex property.
    [ComplexType]
    public class Spot
    {
        public int X { get; set; }
        public Shade Shade { get; set; }
    }

    public class ExpressOrder : Order
    {
        public Info? Extra { get; set; }
    }

    public class Place
    {
        public int Lat { get; set; }
    }

    public class Db(DbContextOptions<Db> options) : DbContext(options)
    {
        public DbSet<Order> Orders { get; set; } = null!;

        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
            => configurationBuilder.Properties<Shade>().HaveConversion<string>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Order>(b =>
            {
                b.Property(o => o.Id).ValueGeneratedNever();
                b.OwnsOne(o => o.Info, i =>
                {
                    i.Property(x => x.Named).HasConversion<string>();
                    i.Property(x => x.Text).HasConversion(v => v.ToString(CultureInfo.InvariantCulture), v => int.Parse(v, CultureInfo.InvariantCulture));
                    i.OwnsOne(x => x.Place);
                });
                b.HasDiscriminator<string>("_t").HasValue<Order>("Order").HasValue<ExpressOrder>("ExpressOrder");
            });
            modelBuilder.Entity<ExpressOrder>().OwnsOne(o => o.Extra, e =>
            {
                e.Ignore(x => x.Place);
                e.Ignore(x => x.Spot);
            });
        }
    }

    public class Fixture : TemporaryDatabaseFixture
    {
        private static Info Values(int n) => new()
        {
            W = n, L = n, D = n + 0.5, M = n + 0.25m, B = true, At = new DateTime(2020, 1, n, 0, 0, 0, DateTimeKind.Utc), G = new Guid(n, 0, 0, new byte[8]),
            Size = Size.Large, Named = Size.Large, Text = n, H = n, S = "s" + n, Place = new() { Lat = n }, Spot = new() { X = n, Shade = Shade.Dark }
        };

        private static List<Order> Orders =>
        [
            new() { Id = 1, Kind = "a", Info = Values(5) },
            new() { Id = 2, Kind = "a", Info = Values(5) },
            new() { Id = 3, Kind = "a" },
            new() { Id = 4, Kind = "b" },
            new() { Id = 5, Kind = "b", Info = Values(6) },
            new() { Id = 6, Kind = "b" }
        ];

        /// <summary>The orders over which a query gives in memory what it should give on the server: a missing object has default values.</summary>
        public static List<Order> InMemory
        {
            get
            {
                var orders = Orders;
                foreach (var order in orders)
                    order.Info ??= new() { Place = new() };
                return orders;
            }
        }

        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();
            await using var db = Create();
            db.AddRange(Orders);
            await db.SaveChangesAsync();
        }

        public Db Create()
            => new(new DbContextOptionsBuilder<Db>()
                .UseMongoDB(Client, MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(MongoQueryProvider.NativeOnly))
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
    }
}
