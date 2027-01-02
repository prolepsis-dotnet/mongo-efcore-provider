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
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// The application's own <c>Equals</c> and <c>==</c> never get an entity without its owned data (#613, #717): entities are compared by key, and a comparison
/// of an entity with another object is right or refused.
/// </summary>
[XUnitCollection("QueryTests")]
public class OwnComparisonOfEntityWithOwnedDataTests : IClassFixture<TemporaryDatabaseFixture>
{
    // Not in the model. Its comparisons read the town, which an entity has in its owned data.
    public abstract class Being
    {
        public abstract string GetTown();

        public static bool operator ==(Being? left, Being? right)
            => left is null ? right is null : right is not null && left.GetTown() == right.GetTown();

        public static bool operator !=(Being? left, Being? right)
            => !(left == right);

        public override bool Equals(object? obj)
            => obj is Being other && GetTown() == other.GetTown();

        public override int GetHashCode()
            => 0;
    }

    public class Reader : Being
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public Home? Home { get; set; }
        public int? LeaderId { get; set; }
        public Reader? Leader { get; set; }

        public override string GetTown()
            => Home is null ? throw new InvalidOperationException($"{Name} came without the home.") : Home.Town;

        public static explicit operator Guest(Reader reader)
            => new() { Id = reader.GetTown() == "Oslo" ? 1 : 2, Town = reader.GetTown() };
    }

    public class Home
    {
        public string Town { get; set; } = "";
    }

    // An entity of its own.
    public class Guest : Being
    {
        public int Id { get; set; }
        public string Town { get; set; } = "";

        public override string GetTown()
            => Town;
    }

    // EF Core doesn't know the field of the key, so it calls the getter.
    public class Member
    {
        private int _stored;

        public int Id
        {
            get => Home is null ? throw new InvalidOperationException("The key was read without the home.") : _stored;
            set => _stored = value;
        }

        public Home? Home { get; set; }
        public int? NextId { get; set; }
        public Member? Next { get; set; }
    }

    // The key is in an indexer of the application's.
    public class Indexed
    {
        private readonly Dictionary<string, object?> _values = [];

        public object? this[string name]
        {
            get => Home is null ? throw new InvalidOperationException("The key was read without the home.") : _values.GetValueOrDefault(name);
            set => _values[name] = value;
        }

        public Home? Home { get; set; }
        public int? NextId { get; set; }
        public Indexed? Next { get; set; }
    }

    // EF Core takes both of these for property bags, but the key is the application's.
    public class DictionaryWithKey : Dictionary<string, object>
    {
        private int _stored;

        public int Id
        {
            get => Home is null ? throw new InvalidOperationException("The key was read without the home.") : _stored;
            set => _stored = value;
        }

        public Home? Home { get; set; }
        public int? NextId { get; set; }
        public DictionaryWithKey? Next { get; set; }
    }

    public class OwnDictionary : IDictionary<string, object>
    {
        private readonly Dictionary<string, object> _values = [];

        public object this[string key]
        {
            get => Home is null ? throw new InvalidOperationException("The key was read without the home.") : _values[key];
            set => _values[key] = value;
        }

        public Home? Home { get; set; }
        public int? NextId { get; set; }
        public OwnDictionary? Next { get; set; }

        ICollection<string> IDictionary<string, object>.Keys => _values.Keys;
        ICollection<object> IDictionary<string, object>.Values => _values.Values;
        int ICollection<KeyValuePair<string, object>>.Count => _values.Count;
        bool ICollection<KeyValuePair<string, object>>.IsReadOnly => false;
        public void Add(string key, object value) => _values.Add(key, value);
        public bool ContainsKey(string key) => _values.ContainsKey(key);
        public bool Remove(string key) => _values.Remove(key);
        public bool TryGetValue(string key, out object value) => _values.TryGetValue(key, out value!);
        void ICollection<KeyValuePair<string, object>>.Add(KeyValuePair<string, object> item) => _values.Add(item.Key, item.Value);
        void ICollection<KeyValuePair<string, object>>.Clear() => _values.Clear();
        bool ICollection<KeyValuePair<string, object>>.Contains(KeyValuePair<string, object> item) => _values.Contains(item);
        void ICollection<KeyValuePair<string, object>>.CopyTo(KeyValuePair<string, object>[] array, int index) => throw new NotSupportedException();
        bool ICollection<KeyValuePair<string, object>>.Remove(KeyValuePair<string, object> item) => throw new NotSupportedException();
        IEnumerator<KeyValuePair<string, object>> IEnumerable<KeyValuePair<string, object>>.GetEnumerator() => _values.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => _values.GetEnumerator();
    }

    public class Holder
    {
        public int Id { get; set; }
        public int? NextId { get; set; }
        public Dictionary<string, object>? Next { get; set; }
    }

    private class DictionaryContext(DbContextOptions<DictionaryContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder mb)
        {
            mb.Entity<DictionaryWithKey>(b =>
            {
                b.ToCollection("ownComparisonMembers");
                b.Property(m => m.Id);
                b.HasKey(m => m.Id);
                b.OwnsOne(m => m.Home);
                b.HasOne(m => m.Next).WithMany().HasForeignKey(m => m.NextId);
            });
            mb.Entity<OwnDictionary>(b =>
            {
                b.ToCollection("ownComparisonMembers");
                b.IndexerProperty<int>("Id");
                b.HasKey("Id");
                b.OwnsOne(m => m.Home);
                b.HasOne(m => m.Next).WithMany().HasForeignKey(m => m.NextId);
            });
            mb.SharedTypeEntity<Dictionary<string, object>>("Bag", b =>
            {
                b.ToCollection("ownComparisonMembers");
                b.IndexerProperty<int>("Id");
                b.HasKey("Id");
                b.OwnsOne<Home>("Home");
            });
            mb.Entity<Holder>(b =>
            {
                b.ToCollection("ownComparisonMembers");
                b.HasOne("Bag", nameof(Holder.Next)).WithMany().HasForeignKey(nameof(Holder.NextId));
            });
        }
    }

    public class Ghost(string town) : Being
    {
        public override string GetTown()
            => town;
    }

    // The client calls the constructor.
    public class Row(bool same, Reader? reader)
    {
        public bool Same { get; } = same;
        public Reader? Reader { get; } = reader;
    }

    public class Ctx(DbContextOptions<Ctx> options) : DbContext(options)
    {
        public DbSet<Reader> Readers { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder mb)
        {
            mb.Entity<Reader>(b =>
            {
                b.ToCollection("ownComparisonReaders");
                b.OwnsOne(r => r.Home);
                b.HasOne(r => r.Leader).WithMany().HasForeignKey(r => r.LeaderId);
            });
            mb.Entity<Guest>().ToCollection("ownComparisonGuests");
            mb.Entity<Indexed>(b =>
            {
                b.ToCollection("ownComparisonMembers");
                b.IndexerProperty<int>("Id");
                b.HasKey("Id");
                b.OwnsOne(m => m.Home);
                b.HasOne(m => m.Next).WithMany().HasForeignKey(m => m.NextId);
            });
            mb.Entity<Member>(b =>
            {
                b.ToCollection("ownComparisonMembers");
                b.OwnsOne(m => m.Home);
                b.HasOne(m => m.Next).WithMany().HasForeignKey(m => m.NextId);
            });
        }
    }

    private readonly TemporaryDatabaseFixture _database;

    public OwnComparisonOfEntityWithOwnedDataTests(TemporaryDatabaseFixture database)
    {
        _database = database;
        var readers = database.MongoDatabase.GetCollection<BsonDocument>("ownComparisonReaders");
        readers.DeleteMany(FilterDefinition<BsonDocument>.Empty);
        readers.InsertMany(
            new[]
            {
                "{ _id: 1, Name: 'ann', LeaderId: 2, Home: { Town: 'Oslo' } }",
                "{ _id: 2, Name: 'bob', LeaderId: 1, Home: { Town: 'Rome' } }",
                "{ _id: 3, Name: 'cat', LeaderId: 1, Home: { Town: 'Oslo' } }"
            }.Select(BsonDocument.Parse));
    }

    private Ctx CreateContext(QueryTrackingBehavior tracking)
        => new(new DbContextOptionsBuilder<Ctx>()
            .UseMongoDB(_database.Client, _database.MongoDatabase.DatabaseNamespace.DatabaseName)
            .UseQueryTrackingBehavior(tracking)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);

    // `other` is in Oslo, like 1 and 3, and the leader of 2 and 3 is 1.
    private static Dictionary<string, (bool[] Right, Func<IQueryable<Reader>, IQueryable<Row>> Query)> Comparisons(Being other)
    {
        object something = other;
        return new()
        {
            ["Equals(object)"] = ([true, false, true], q => q.Select(r => new Row(r.Equals(something), r))),
            ["Equals of the object"] = ([true, false, true], q => q.Select(r => new Row(something.Equals(r), r))),
            ["static Equals"] = ([true, false, true], q => q.Select(r => new Row(Equals(r, something), r))),
            ["static Equals, the other way around"] = ([true, false, true], q => q.Select(r => new Row(Equals(something, r), r))),
            ["operator"] = ([true, false, true], q => q.Select(r => new Row(r == other, r))),
            ["operator, the other way around"] = ([true, false, true], q => q.Select(r => new Row(other == r, r))),
            ["unequal"] = ([false, true, false], q => q.Select(r => new Row(r != other, r))),
            ["reference, Equals(object)"] = ([false, true, true], q => q.Select(r => new Row(r.Leader!.Equals(something), r))),
            ["reference, static Equals"] = ([false, true, true], q => q.Select(r => new Row(Equals(r.Leader, something), r))),
            ["reference, operator"] = ([false, true, true], q => q.Select(r => new Row(r.Leader == other, r))),
            ["reference, unequal"] = ([true, false, false], q => q.Select(r => new Row(r.Leader != other, r))),
            ["the reference beside it"] = ([false, true, true], q => q.Select(r => new Row(r.Leader == other, r.Leader))),
            ["list"] = ([true, false, true], q => q.Select(r => new Row(new List<Being> { other }.Contains(r), r)))
        };
    }

    public static TheoryData<string, QueryTrackingBehavior> Names
    {
        get
        {
            var data = new TheoryData<string, QueryTrackingBehavior>();
            foreach (var name in Comparisons(new Ghost("")).Keys)
            {
                data.Add(name, QueryTrackingBehavior.TrackAll);
                data.Add(name, QueryTrackingBehavior.NoTracking);
                data.Add(name, QueryTrackingBehavior.NoTrackingWithIdentityResolution);
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Object_of_another_class(string name, QueryTrackingBehavior tracking)
        => RightOrRefused(new Ghost("Oslo"), name, tracking);

    [Theory]
    [MemberData(nameof(Names))]
    public void Entity_of_another_type(string name, QueryTrackingBehavior tracking)
        => RightOrRefused(new Guest { Id = 1, Town = "Oslo" }, name, tracking);

    // EF Core doesn't load the owned data for an operand of `==`, so the operator of the application isn't called.
    [Theory]
    [InlineData("operator")]
    [InlineData("reference, operator")]
    [InlineData("reference, unequal")]
    [InlineData("the reference beside it")]
    public void Operator_of_the_application_is_refused_for_another_object(string name)
    {
        foreach (var tracking in new[] { QueryTrackingBehavior.TrackAll, QueryTrackingBehavior.NoTracking })
        {
            using var db = CreateContext(tracking);
            var message = Assert.Throws<NativeTranslationNotSupportedException>(
                () => Comparisons(new Ghost("Oslo"))[name].Query(db.Readers.OrderBy(r => r.Id)).ToList()).Message;

            Assert.Contains("without its owned data in 'Home'", message);
        }
    }

    // It does for an argument of a method.
    [Theory]
    [InlineData("Equals(object)", new[] { true, false, true })]
    [InlineData("static Equals", new[] { true, false, true })]
    [InlineData("reference, Equals(object)", new[] { false, true, true })]
    [InlineData("list", new[] { true, false, true })]
    public void Equals_of_the_application_is_answered_for_another_object(string name, bool[] expected)
    {
        using var db = CreateContext(QueryTrackingBehavior.NoTracking);

        Assert.Equal(expected, Comparisons(new Ghost("Oslo"))[name].Query(db.Readers.OrderBy(r => r.Id)).ToList().Select(r => r.Same));
    }

    // EF Core doesn't load the owned data of the first entity of a group either.
    [Theory]
    [InlineData(QueryTrackingBehavior.TrackAll)]
    [InlineData(QueryTrackingBehavior.NoTracking)]
    [InlineData(QueryTrackingBehavior.NoTrackingWithIdentityResolution)]
    public void Conversion_of_the_application_is_refused_without_the_owned_data(QueryTrackingBehavior tracking)
    {
        using var db = CreateContext(tracking);
        Guest guest = new() { Id = 1 };
        Guest? noGuest = null;
        Reader ann = new() { Id = 1 };
        var first = db.Readers.GroupBy(r => r.LeaderId).Select(g => g.OrderBy(r => r.Id).First());

        Refused(first.Select(r => new { r.Id, Same = (Guest)r == guest }));
        Refused(first.Select(r => new { r.Id, Same = (Guest)r != guest }));
        Refused(first.Select(r => new { r.Id, Same = guest == (Guest)r }));
        Refused(first.Select(r => new { r.Id, Same = ((Guest)r).Equals(guest) }));
        Refused(first.Select(r => new { r.Id, Same = Equals((Guest)r, guest) }));
        Refused(first.Select(r => new { r.Id, Same = (Guest)r == noGuest }));
        Refused(first.Select(r => new { r.Id, Same = (Guest)r == guest ? "yes" : "no" }));
        Assert.Equal(["1 True", "2 False"], first.Select(r => new { r.Id, Same = r == ann }).ToList().OrderBy(r => r.Id).Select(r => $"{r.Id} {r.Same}"));

        static void Refused<T>(IQueryable<T> query)
            => Assert.Throws<NativeTranslationNotSupportedException>(() => query.ToList());
    }

    [Fact]
    public void Key_that_the_application_computes_is_not_read_without_the_owned_data()
    {
        var members = _database.MongoDatabase.GetCollection<BsonDocument>("ownComparisonMembers");
        members.DeleteMany(FilterDefinition<BsonDocument>.Empty);
        members.InsertMany(
            new[] { "{ _id: 1, NextId: 2, Home: { Town: 'Oslo' } }", "{ _id: 2, NextId: 1, Home: { Town: 'Rome' } }" }.Select(BsonDocument.Parse));
        using var db = CreateContext(QueryTrackingBehavior.NoTracking);
        Member two = new() { Id = 2, Home = new() };
        Indexed second = new() { Home = new(), ["Id"] = 2 };

        Assert.Contains("without its owned data in 'Home'",
            Assert.Throws<NativeTranslationNotSupportedException>(() => db.Set<Member>().Select(m => new Row(m.Next == two, null)).ToList()).Message);
        Assert.Contains("without its owned data in 'Home'",
            Assert.Throws<NativeTranslationNotSupportedException>(() => db.Set<Indexed>().Select(m => new Row(m.Next == second, null)).ToList()).Message);
    }

    [Fact]
    public void Key_of_a_dictionary_is_read_without_the_owned_data_only_by_the_indexer_of_the_framework()
    {
        var members = _database.MongoDatabase.GetCollection<BsonDocument>("ownComparisonMembers");
        members.DeleteMany(FilterDefinition<BsonDocument>.Empty);
        members.InsertMany(
            new[] { "{ _id: 1, NextId: 2, Home: { Town: 'Oslo' } }", "{ _id: 2, NextId: 1, Home: { Town: 'Rome' } }" }.Select(BsonDocument.Parse));
        using var db = new DictionaryContext(new DbContextOptionsBuilder<DictionaryContext>()
            .UseMongoDB(_database.Client, _database.MongoDatabase.DatabaseNamespace.DatabaseName)
            .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);
        DictionaryWithKey withKey = new() { Home = new(), Id = 2 };
        OwnDictionary own = new() { Home = new(), ["Id"] = 2 };
        Dictionary<string, object> bag = new() { ["Id"] = 2 };

        Assert.Multiple(
            () => Refused(() => db.Set<DictionaryWithKey>().Select(m => new Row(m.Next == withKey, null)).ToList()),
            () => Refused(() => db.Set<OwnDictionary>().Select(m => new Row(m.Next == own, null)).ToList()),
            () => Assert.Equal([true, false], db.Set<Holder>().OrderBy(h => h.Id).Select(h => new Row(h.Next == bag, null)).ToList().Select(r => r.Same)));

        static void Refused(Action query)
            => Assert.Contains("without its owned data in 'Home'", Assert.Throws<NativeTranslationNotSupportedException>(query).Message);
    }

    // By key, so this one needs no home: reading its town would throw.
    [Theory]
    [MemberData(nameof(Names))]
    public void Entity_of_the_same_type(string name, QueryTrackingBehavior tracking)
    {
        using var db = CreateContext(tracking);
        var isReference = name.Contains("reference", StringComparison.Ordinal);
        var isUnequal = name.Contains("unequal", StringComparison.Ordinal);

        var rows = Comparisons(new Reader { Id = 1 })[name].Query(db.Readers.OrderBy(r => r.Id)).ToList();

        Assert.Equal(new[] { 1, 2, 3 }.Select(id => (isReference ? id != 1 : id == 1) != isUnequal), rows.Select(r => r.Same));
        Assert.All(rows, r => Assert.NotNull(r.Reader!.Home));
    }

    private void RightOrRefused(Being other, string name, QueryTrackingBehavior tracking)
    {
        using var db = CreateContext(tracking);
        var (right, query) = Comparisons(other)[name];
        List<Row> rows;
        try
        {
            rows = query(db.Readers.OrderBy(r => r.Id)).ToList();
        }
        catch (NativeTranslationNotSupportedException)
        {
            return;
        }

        Assert.Equal(right, rows.Select(r => r.Same));
        Assert.All(rows, r => Assert.NotNull(r.Reader!.Home));
    }
}
