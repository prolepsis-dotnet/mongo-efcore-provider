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

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// An entity that the client makes only to read a value from it isn't tracked, whichever reader makes it (#785): it lacks its owned data, and the next save would
/// remove that data from the document. The entity here has one owned object and nothing else, so the rows are read in one pass.
/// </summary>
[XUnitCollection("QueryTests")]
public class OwnedDataOfReferenceBesideValueTests : IClassFixture<TemporaryDatabaseFixture>
{
    private const string Collection = "ownedDataBesideValue";

    public class Node
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public Home? Home { get; set; }
        public int? NextId { get; set; }
        public Node? Next { get; set; }
    }

    public class Home
    {
        public string Town { get; set; } = "";
    }

    // The client calls the constructor.
    public class Row(object? value, Node? node)
    {
        public object? Value { get; } = value;
        public Node? Node { get; } = node;
    }

    public class Ctx(DbContextOptions<Ctx> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder mb)
            => mb.Entity<Node>(b =>
            {
                b.ToCollection(Collection);
                b.OwnsOne(n => n.Home);
                b.HasOne(n => n.Next).WithMany().HasForeignKey(n => n.NextId);
            });
    }

    private readonly TemporaryDatabaseFixture _database;

    public OwnedDataOfReferenceBesideValueTests(TemporaryDatabaseFixture database)
        => _database = database;

    private static readonly Dictionary<string, Func<IQueryable<Node>, IQueryable<object>>> Queries = new()
    {
        ["key, reference"] = q => q.Select(n => new Row(n.Id, n.Next)),
        ["foreign key, reference"] = q => q.Select(n => new Row(n.NextId, n.Next)),
        ["name, reference"] = q => q.Select(n => new Row(n.Name, n.Next)),
        ["name, root"] = q => q.Select(n => new Row(n.Name, n)),
        ["name of the reference, root"] = q => q.Select(n => new Row(n.Next!.Name, n)),
        ["name of the reference, reference"] = q => q.Select(n => new Row(n.Next!.Name, n.Next)),
        ["null test, reference"] = q => q.Select(n => new Row(n == null, n!.Next)),
        ["null test of the reference, root"] = q => q.Select(n => new Row(n.Next == null, n)),
        ["type test, reference"] = q => q.Select(n => new Row(n is Node, n.Next)),
        ["join"] = q => q.Join(q, a => a.NextId, b => b.Id, (a, b) => new Row(a.Name, b)),
        ["join, the other side"] = q => q.Join(q, a => a.NextId, b => b.Id, (a, b) => new Row(b.Name, a)),

        // Compared by key (#613).
        ["comparison, reference"] = q => q.Select(n => new Row(n.Next == n, n.Next)),
        ["comparison, root"] = q => q.Select(n => new Row(n.Next == n, n)),
        ["comparison, nothing else"] = q => q.Select(n => new Row(n.Next == n, null)),
        ["comparison with a variable, reference"] = q => q.Select(n => new Row(n == Second, n.Next)),
        ["comparison of the reference with a variable, reference"] = q => q.Select(n => new Row(n.Next != Second, n.Next)),
        ["comparison with a variable that is null, reference"] = q => q.Select(n => new Row(n == Nobody, n.Next)),
        ["Equals, reference"] = q => q.Select(n => new Row(n.Equals(Second), n.Next)),
        ["comparison, join"] = q => q.Join(q, a => a.NextId, b => b.Id, (a, b) => new Row(a == b, b)),
        ["comparison in an object"] = q => q.Select(n => new { V = Describe(n == Second), n.Next }),

        // No entity is returned.
        ["only a type test"] = q => q.Select(n => new Row(n is Node, null)),
        ["only a null test"] = q => q.Select(n => new Row(n == null, null)),
        ["only a name"] = q => q.Select(n => new Row(n.Name, null)),
        ["only a null test of the reference"] = q => q.Select(n => new Row(n.Next == null, null)),
        ["only a name of the reference"] = q => q.Select(n => new Row(n.Next!.Name, null)),
        ["array of a type test"] = q => q.Select(n => new[] { n is Node }),
        ["array of a null test"] = q => q.Select(n => new[] { n == null }),
        ["method, name"] = q => q.Select(n => Describe(n.Name)),
        ["method, type test"] = q => q.Select(n => Describe(n is Node)),
        ["method, type test and name"] = q => q.Select(n => Describe(n is Node, n.Name)),
        ["method, null test and name"] = q => q.Select(n => Describe(n == null, n!.Name)),
        ["method, type test and entity"] = q => q.Select(n => new Row(Describe(n is Node, n.Name), n)),
        ["method in an object"] = q => q.Select(n => new { V = Describe(n is Node, n.Name) })
    };

    private static Node Second => new() { Id = 2 };

    private static Node? Nobody => null;

    private static string Describe(params object?[] values)
        => string.Join(" ", values);

    public static TheoryData<string, QueryTrackingBehavior, string> Cases
    {
        get
        {
            var data = new TheoryData<string, QueryTrackingBehavior, string>();
            foreach (var name in Queries.Keys)
            {
                foreach (var tracking in new[] { QueryTrackingBehavior.TrackAll, QueryTrackingBehavior.NoTracking, QueryTrackingBehavior.NoTrackingWithIdentityResolution })
                {
                    // The next node of each: a cycle, a node that is its own, and one without.
                    data.Add(name, tracking, "2 1 1");
                    data.Add(name, tracking, "2 2 null");
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Saving_what_the_query_tracks_keeps_the_owned_data(string name, QueryTrackingBehavior tracking, string links)
    {
        var collection = _database.MongoDatabase.GetCollection<BsonDocument>(Collection);
        collection.DeleteMany(FilterDefinition<BsonDocument>.Empty);
        collection.InsertMany(
            links.Split(' ').Select((next, i) => BsonDocument.Parse($"{{ _id: {i + 1}, Name: 'n{i + 1}', NextId: {next}, Home: {{ Town: 't{i + 1}' }} }}")));
        var before = Documents();

        using (var db = new Ctx(new DbContextOptionsBuilder<Ctx>()
                   .UseMongoDB(_database.Client, _database.MongoDatabase.DatabaseNamespace.DatabaseName)
                   .UseQueryTrackingBehavior(tracking)
                   .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                   .Options))
        {
            var rows = Queries[name](db.Set<Node>()).ToList();

            Assert.Equal(3, rows.Count + (name.Contains("join", StringComparison.Ordinal) ? links.Count(l => l == 'n') : 0));
            Assert.All(rows.OfType<Row>().Where(r => r.Node is not null), r => Assert.Equal($"t{r.Node!.Id}", r.Node.Home?.Town));
            Assert.All(db.ChangeTracker.Entries<Node>(), e => Assert.Equal($"t{e.Entity.Id}", e.Entity.Home?.Town));
            foreach (var entry in db.ChangeTracker.Entries<Node>().ToList())
                entry.State = EntityState.Modified;

            db.SaveChanges();
        }

        Assert.Equal(before, Documents());

        List<string> Documents()
            => collection.Find(FilterDefinition<BsonDocument>.Empty).Sort(new BsonDocument("_id", 1)).ToList().Select(d => d.ToJson()).ToList();
    }
}
