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

// Bulk ExecuteUpdate/ExecuteDelete exist from EF9.
#if !EF8
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Extensions;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// Every bulk-operation failure wraps its detail in EF's "The LINQ expression '...' could not be translated" with the
/// captured query printed; the print redacts inlined literals (<c>?</c>), so a filter or setter literal (a password, PII)
/// never lands in exception text, which <c>EnableSensitiveDataLogging</c> does not gate. One row per wrapper site.
/// </summary>
[XUnitCollection("UpdateTests")]
public class BulkOperationMessageRedactionTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public class Addr
    {
        public string City { get; set; } = null!;
        public int Code { get; set; }
    }

    public class Account
    {
        public ObjectId Id { get; set; }
        public string Name { get; set; } = null!;
        public string Secret { get; set; } = null!;
        public int Converted { get; set; }

        /// <summary>Stored as an ObjectId, which most texts can't be.</summary>
        public string Reference { get; set; } = null!;

        public Addr Billing { get; set; } = null!;
        public Addr Shipping { get; set; } = null!;
    }

    private static void Configure(ModelBuilder mb)
        => mb.Entity<Account>(b =>
        {
            b.Property(a => a.Converted).HasConversion<string>();
            b.Property(a => a.Reference).HasBsonRepresentation(BsonType.ObjectId);
            b.ComplexProperty(a => a.Billing, c => c.Property(x => x.Code).Metadata.SetBsonRepresentation(BsonType.String, null, null));
            b.ComplexProperty(a => a.Shipping);
        });

    private SingleEntityDbContext<Account> Context(bool sensitive = false)
    {
        var collection = database.NewCollection<Account>(nameof(BulkOperationMessageRedactionTests) + Guid.NewGuid().ToString("N")[..6]);
        collection.Database.GetCollection<BsonDocument>(collection.CollectionNamespace.CollectionName).InsertOne(new BsonDocument
        {
            { "_id", ObjectId.GenerateNewId() }, { "Name", "ann" }, { "Secret", "s" }, { "Converted", "1" }, { "Reference", ObjectId.GenerateNewId() },
            { "Billing", new BsonDocument { { "City", "Paris" }, { "Code", "1" } } }, { "Shipping", new BsonDocument { { "City", "Rome" }, { "Code", 2 } } }
        });
        return SingleEntityDbContext.Create(collection, Configure, null, 
            b => b.EnableSensitiveDataLogging(sensitive).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));
    }

    private static void AssertRedacted(Func<int> operation, string detail)
    {
        var ex = Assert.ThrowsAny<InvalidOperationException>(() => operation());
        Assert.Contains("could not be translated", ex.FullMessage());
        Assert.Contains(detail, ex.FullMessage());
        Assert.DoesNotContain("hunter2-literal", ex.FullMessage(skipEfWrapper: true));
        Assert.DoesNotContain("secret-suffix", ex.FullMessage(skipEfWrapper: true));
        // The shape stays: the filter's member and the placeholder.
        Assert.Contains("Secret == ?", ex.FullMessage());
    }

    [Fact]
    public void Self_referencing_setter_over_a_converted_property()
    {
        using var db = Context();
        AssertRedacted(() => db.Entities.Where(a => a.Secret == "hunter2-literal")
            .ExecuteUpdate(s => s.SetProperty(a => a.Name, a => a.Name + "secret-suffix").SetProperty(a => a.Converted, a => a.Converted + 1)),
            "uses a value converter");
    }

    [Fact]
    public void Self_referencing_setter_over_a_represented_complex_leaf()
    {
        using var db = Context();
        AssertRedacted(() => db.Entities.Where(a => a.Secret == "hunter2-literal")
            .ExecuteUpdate(s => s.SetProperty(a => a.Name, a => a.Name + "secret-suffix").SetProperty(a => a.Billing.Code, a => a.Shipping.Code)),
            "BsonRepresentation");
    }

    [Fact]
    public void Whole_complex_value_from_the_row()
    {
        using var db = Context();
        AssertRedacted(() => db.Entities.Where(a => a.Secret == "hunter2-literal")
            .ExecuteUpdate(s => s.SetProperty(a => a.Name, a => a.Name + "secret-suffix").SetProperty(a => a.Billing, a => a.Shipping)),
            "from a value that reads the entity being updated");
    }

    [Fact]
    public void Overlapping_setter_paths()
    {
        using var db = Context();
        AssertRedacted(() => db.Entities.Where(a => a.Secret == "hunter2-literal")
            .ExecuteUpdate(s => s.SetProperty(a => a.Name, a => a.Name + "secret-suffix")
                .SetProperty(a => a.Billing, new Addr { City = "x", Code = 1 }).SetProperty(a => a.Billing.City, "y")),
            "one is stored inside the other");
    }

    [Fact]
    public void Unsupported_bulk_source_operator()
    {
        using var db = Context();
        AssertRedacted(() => db.Entities.Where(a => a.Secret == "hunter2-literal").Where(a => a.Name != "secret-suffix").Reverse().ExecuteDelete(),
            "is not supported in a bulk delete or update");
    }

    private static readonly Dictionary<string, Func<IQueryable<Account>, string, int>> ValuesThatCantBeWritten = new()
    {
        ["delete, filter"] = (q, value) => q.Where(a => a.Reference == value).ExecuteDelete(),
        ["delete in two phases, filter"] = (q, value) => q.Where(a => a.Reference == value).OrderBy(a => a.Id).Take(1).ExecuteDelete(),
        ["update, filter"] = (q, value) => q.Where(a => a.Reference == value).ExecuteUpdate(s => s.SetProperty(a => a.Name, "x")),
        ["update, constant setter"] = (q, value) => q.ExecuteUpdate(s => s.SetProperty(a => a.Reference, value)),
        ["update, computed setter"] =
            (q, value) => q.ExecuteUpdate(s => s.SetProperty(a => a.Reference, a => a.Name == "ann" ? value : a.Reference)),
    };

    public static TheoryData<string> ValuesThatCantBeWrittenNames => [.. ValuesThatCantBeWritten.Keys];

    // The message comes from a serializer, which quotes the value.
    [Theory]
    [MemberData(nameof(ValuesThatCantBeWrittenNames))]
    public void A_captured_value_that_its_serializer_refuses(string name)
    {
        using var db = Context();

        var ex = Assert.Throws<InvalidOperationException>(() => ValuesThatCantBeWritten[name](db.Entities, "hunter2"));

        Assert.DoesNotContain("hunter2", ex.ToString());
        Assert.Contains("could not be translated", ex.FullMessage());
        Assert.Contains(nameof(FormatException), ex.FullMessage());
        Assert.Contains(nameof(DbContextOptionsBuilder.EnableSensitiveDataLogging), ex.FullMessage());
    }

    [Fact]
    public void A_message_of_the_provider_is_shown()
    {
        using var db = Context();
        var count = -1;

        var ex = Assert.Throws<InvalidOperationException>(() => db.Entities.OrderBy(a => a.Id).Take(count).ExecuteDelete());

        Assert.Contains("Take must be positive; got -1", ex.FullMessage());
    }

    [Theory]
    [MemberData(nameof(ValuesThatCantBeWrittenNames))]
    public void A_captured_value_is_shown_with_sensitive_data_logging(string name)
    {
        using var db = Context(sensitive: true);

        var ex = Assert.Throws<InvalidOperationException>(() => ValuesThatCantBeWritten[name](db.Entities, "hunter2"));

        Assert.Contains("'hunter2' is not a valid 24 digit hex string.", ex.FullMessage());
        Assert.IsType<FormatException>(ex.InnerException);
    }
}
#endif
