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

using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;
using MongoDB.Driver.Linq;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// F5: a regex runs on the STORED value, so a string stored as a BSON ObjectId (<c>[BsonRepresentation(ObjectId)]</c>)
/// cannot be searched with <c>StartsWith</c>/<c>EndsWith</c>/<c>Contains</c>/<c>Like</c>/<c>Regex.IsMatch</c>/case-folded
/// equality. The native translator declines these rather than emit a regex that silently matches nothing (<c>[]</c>), so the
/// query is refused.
/// A plain string property of the same shapes still translates natively.
/// </summary>
public class NativeRepresentedStringMethodTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public class Doc
    {
        [BsonRepresentation(BsonType.ObjectId)]
        public string Id { get; set; } = "";

        public string Code { get; set; } = "";
    }

    private static readonly ObjectId Oid1 = ObjectId.Parse("507f1f77bcf86cd799439011");
    private static readonly ObjectId Oid2 = ObjectId.Parse("607f1f77bcf86cd799439022");

    private TestCollection<Doc> Seed()
    {
        var name = TemporaryDatabaseFixtureBase.CreateCollectionName(Guid.NewGuid().ToString("N")[..8]);
        database.MongoDatabase.GetCollection<BsonDocument>(name).InsertMany(
        [
            new BsonDocument { { "_id", Oid1 }, { "Code", "Alpha" } },
            new BsonDocument { { "_id", Oid2 }, { "Code", "beta" } }
        ]);
        return database.OpenCollection<Doc>(name);
    }

    private static SingleEntityDbContext<Doc> Create(TestCollection<Doc> collection, MongoQueryProvider mode)
        => SingleEntityDbContext.Create(
            collection,
            optionsBuilderAction: b =>
            {
                b.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
                new MongoDbContextOptionsBuilder(b).UseQueryProvider(mode);
            });

    private static List<string> Run(SingleEntityDbContext<Doc> db, Expression<Func<Doc, bool>> predicate)
        => db.Entities.AsNoTracking().Where(predicate).Select(d => d.Code).ToList();

    private void AssertDeclined(Expression<Func<Doc, bool>> predicate)
    {
        using var db = Create(Seed(), MongoQueryProvider.NativeOnly);

        Assert.Throws<NativeTranslationNotSupportedException>(() => Run(db, predicate));
    }

    private void AssertNativeAndExpected(Expression<Func<Doc, bool>> predicate, string[] expected)
    {
        var collection = Seed();
        foreach (var mode in new[] { MongoQueryProvider.NativeOnly, MongoQueryProvider.Native })
        {
            using var db = Create(collection, mode);
            Assert.Equal(expected, Run(db, predicate).OrderBy(x => x, StringComparer.Ordinal).ToArray());
        }
    }

    [Fact] public void StartsWith_declines() => AssertDeclined(d => d.Id.StartsWith("507f"));
    [Fact] public void EndsWith_declines() => AssertDeclined(d => d.Id.EndsWith("011"));
    [Fact] public void Contains_declines() => AssertDeclined(d => d.Id.Contains("f1f7"));
    [Fact] public void ToLower_equality_declines() => AssertDeclined(d => d.Id.ToLower() == "507f1f77bcf86cd799439011");

    [Fact]
    public void Like_declines()
        => AssertDeclined(d => EF.Functions.Like(d.Id, "507f%"));

    [Fact] public void Regex_IsMatch_declines() => AssertDeclined(d => Regex.IsMatch(d.Id, "^507f"));

    [Fact]
    public void Equals_ignore_case_declines()
        => AssertDeclined(d => string.Equals(d.Id, "507F1F77BCF86CD799439011", StringComparison.OrdinalIgnoreCase));

    [Fact]
    public void Reversed_Regex_IsMatch_declines()
        => AssertDeclined(d => Regex.IsMatch("507f1f77bcf86cd799439011", d.Id));

    [Fact]
    public void Regex_IsMatch_with_represented_pattern_field_declines()
        => AssertDeclined(d => Regex.IsMatch(d.Code, d.Id));

    [Fact]
    public void Field_to_field_StartsWith_declines()
        => AssertDeclined(d => d.Code.StartsWith(d.Id));

    // Controls: the same shapes over a plain string property still translate natively and return correct rows.
    [Fact] public void Control_StartsWith() => AssertNativeAndExpected(d => d.Code.StartsWith("Al"), ["Alpha"]);
    [Fact] public void Control_EndsWith() => AssertNativeAndExpected(d => d.Code.EndsWith("eta"), ["beta"]);
    [Fact] public void Control_Contains() => AssertNativeAndExpected(d => d.Code.Contains("lph"), ["Alpha"]);
    [Fact] public void Control_ToLower_equality() => AssertNativeAndExpected(d => d.Code.ToLower() == "alpha", ["Alpha"]);
    [Fact] public void Control_Like() => AssertNativeAndExpected(d => EF.Functions.Like(d.Code, "Al%"), ["Alpha"]);
    [Fact] public void Control_Regex_IsMatch() => AssertNativeAndExpected(d => Regex.IsMatch(d.Code, "^Al"), ["Alpha"]);

    [Fact]
    public void Control_Equals_ignore_case()
        => AssertNativeAndExpected(d => string.Equals(d.Code, "ALPHA", StringComparison.OrdinalIgnoreCase), ["Alpha"]);
}
