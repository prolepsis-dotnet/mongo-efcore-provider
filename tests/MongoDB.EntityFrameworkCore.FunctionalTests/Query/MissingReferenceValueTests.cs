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
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// A value of a reference that is not there, cast to a nullable type, is null: also as an argument of a constructor, which the client computes, and as a
/// converted value in a whole composite key. Each result is compared with the same query over objects, written with <c>?.</c>.
/// </summary>
public class MissingReferenceValueTests(MissingReferenceValueTests.Fixture fixture) : IClassFixture<MissingReferenceValueTests.Fixture>
{
    private static readonly Dictionary<string, (Func<Db, IEnumerable<object?>> Query, Func<List<Order>, IEnumerable<object?>> Expected)> Queries = new()
    {
        // Arguments of a constructor
        ["Record"] = Select(q => q.Select(o => new Row<int?>(o.Name, (int?)o.Customer!.Rank)), o => new Row<int?>(o.Name, o.Customer?.Rank)),
        ["Tuple"] = Select(q => q.Select(o => new Tuple<string?, int?>(o.Name, o.Customer!.Rank)), o => new Tuple<string?, int?>(o.Name, o.Customer?.Rank)),
        ["Struct"] = Select(q => q.Select(o => (object)new KeyValuePair<string?, int?>(o.Name, o.Customer!.Rank)), o => new KeyValuePair<string?, int?>(o.Name, o.Customer?.Rank)),
        ["Key_of_the_reference"] = Select(q => q.Select(o => new Row<int?>(o.Name, o.Customer!.Id)), o => new Row<int?>(o.Name, o.Customer?.Id)),
        ["Converted_enum"] = Select(q => q.Select(o => new Row<Level?>(o.Name, o.Customer!.Level)), o => new Row<Level?>(o.Name, o.Customer?.Level)),
        ["Bool"] = Select(q => q.Select(o => new Row<bool?>(o.Name, o.Customer!.Active)), o => new Row<bool?>(o.Name, o.Customer?.Active)),
        ["Date"] = Select(q => q.Select(o => new Row<DateTime?>(o.Name, o.Customer!.Since)), o => new Row<DateTime?>(o.Name, o.Customer?.Since)),
        ["Local_date"] = Select(q => q.Select(o => new Row<DateTime?>(o.Name, o.Customer!.Local)), o => new Row<DateTime?>(o.Name, o.Customer?.Local)),
        ["Decimal"] = Select(q => q.Select(o => new Row<decimal?>(o.Name, o.Customer!.Price)), o => new Row<decimal?>(o.Name, o.Customer?.Price)),
        ["As_another_number"] = Select(q => q.Select(o => new Row<long?>(o.Name, (long?)o.Customer!.Rank)), o => new Row<long?>(o.Name, o.Customer?.Rank)),
        ["Computed"] = Select(q => q.Select(o => new Row<int?>(o.Name, (int?)o.Customer!.Rank + 1)), o => new Row<int?>(o.Name, o.Customer?.Rank + 1)),
        ["Computed_ahead_of_the_cast"] = Select(q => q.Select(o => new Row<int?>(o.Name, (int?)(o.Customer!.Rank + 1))), o => new Row<int?>(o.Name, o.Customer?.Rank + 1)),
        ["Coalesced"] = Select(q => q.Select(o => new Row<int>(o.Name, (int?)o.Customer!.Rank ?? -1)), o => new Row<int>(o.Name, o.Customer?.Rank ?? -1)),
        ["After_a_null_check"] = Select(q => q.Select(o => new Row<int?>(o.Name, o.Customer == null ? null : (int?)o.Customer.Rank)), o => new Row<int?>(o.Name, o.Customer?.Rank)),
        ["Two_references"] = Select(q => q.Select(o => new Row<int?>(o.Customer!.Name, o.Other!.Rank)), o => new Row<int?>(o.Customer?.Name, o.Other?.Rank)),
        ["Owned_by_the_reference"] = Select(q => q.Select(o => new Row<int?>(o.Name, o.Customer!.Home!.Number)), o => new Row<int?>(o.Name, o.Customer?.Home?.Number)),
        ["Owned"] = Select(q => q.Select(o => new Row<int?>(o.Name, o.Home!.Number)), o => new Row<int?>(o.Name, o.Home?.Number)),
        ["Reference_of_a_reference"] = Select(q => q.Select(o => new Row<int?>(o.Name, o.Customer!.Parent!.Rank)), o => new Row<int?>(o.Name, o.Customer?.Parent?.Rank)),
        ["Beside_the_entity"] = Select(
            q => q.Select(o => new Tuple<Order, int?>(o, o.Customer!.Rank)).AsEnumerable().Select(r => (object?)(r.Item1.Id, r.Item2)), o => (o.Id, o.Customer?.Rank)),
        ["Left_join"] = (
            db => from o in db.Orders
                  join c in db.Customers on o.CustomerId equals c.Id into customers
                  from c in customers.DefaultIfEmpty()
                  orderby o.Id
                  select new Row<int?>(o.Name, c.Rank),
            x => x.Select(o => new Row<int?>(o.Name, o.Customer?.Rank))),
        ["Filtered"] = (
            db => db.Orders.Where(o => o.Customer != null).OrderBy(o => o.Id).Select(o => new Row<int>(o.Name, o.Customer!.Rank)),
            x => x.Where(o => o.Customer != null).Select(o => new Row<int>(o.Name, o.Customer!.Rank))),

        // Whole composite keys
        ["Key"] = Group(q => q.GroupBy(o => new { L = (Level?)o.Customer!.Level }).Select(g => g.Key), x => x.GroupBy(o => new { L = o.Customer?.Level }).Select(g => g.Key)),
        ["Key_with_two_members"] = Group(q => q.GroupBy(o => new { o.Name, L = (Level?)o.Customer!.Level }).Select(g => g.Key), x => x.GroupBy(o => new { o.Name, L = o.Customer?.Level }).Select(g => g.Key)),
        ["Key_in_an_object"] = Group(q => q.GroupBy(o => new { L = (Level?)o.Customer!.Level }).Select(g => new { g.Key, N = g.Count() }), x => x.GroupBy(o => new { L = o.Customer?.Level }).Select(g => new { g.Key, N = g.Count() })),
        ["Key_and_its_member"] = Group(q => q.GroupBy(o => new { L = (Level?)o.Customer!.Level }).Select(g => new { g.Key, g.Key.L }), x => x.GroupBy(o => new { L = o.Customer?.Level }).Select(g => new { g.Key, g.Key.L })),
        ["Key_after_a_null_check"] = Group(q => q.GroupBy(o => new { L = o.Customer == null ? null : (Level?)o.Customer.Level }).Select(g => g.Key), x => x.GroupBy(o => new { L = o.Customer?.Level }).Select(g => g.Key)),
        ["Key_with_converted_text"] = Group(q => q.GroupBy(o => new { o.Customer!.Code }).Select(g => g.Key), x => x.GroupBy(o => new { Code = o.Customer?.Code }).Select(g => g.Key)),
        ["Key_with_a_number"] = Group(q => q.GroupBy(o => new { R = (int?)o.Customer!.Rank }).Select(g => g.Key), x => x.GroupBy(o => new { R = o.Customer?.Rank }).Select(g => g.Key)),
        ["Row_as_the_key"] = Group(q => q.Select(o => new { L = (Level?)o.Customer!.Level }).GroupBy(r => r).Select(g => g.Key), x => x.GroupBy(o => new { L = o.Customer?.Level }).Select(g => g.Key)),

        // Math.Max, Min and Sign, which the server's operators answer with a number for a null (#588)
        ["Max"] = Select(q => q.Select(o => new { o.Id, V = (int?)Math.Max(o.Customer!.Rank, 5) }), o => new { o.Id, V = Max(o.Customer?.Rank, 5) }),
        ["Max_of_a_constant_first"] = Select(q => q.Select(o => new { o.Id, V = (int?)Math.Max(5, o.Customer!.Rank) }), o => new { o.Id, V = Max(o.Customer?.Rank, 5) }),
        ["Max_with_a_variable"] = Select(q => q.Select(o => new { o.Id, V = (int?)Math.Max(o.Customer!.Rank, _two) }), o => new { o.Id, V = Max(o.Customer?.Rank, 2) }),
        ["Max_owned"] = Select(q => q.Select(o => new { o.Id, V = (int?)Math.Max(o.Home!.Number, 5) }), o => new { o.Id, V = Max(o.Home?.Number, 5) }),
        ["Max_owned_by_the_reference"] = Select(
            q => q.Select(o => new { o.Id, V = (int?)Math.Max(o.Customer!.Home!.Number, 9) }), o => new { o.Id, V = Max(o.Customer?.Home?.Number, 9) }),
        ["Max_of_two_references"] = Select(
            q => q.Select(o => new { o.Id, V = (int?)Math.Max(o.Customer!.Rank, o.Other!.Rank) }), o => new { o.Id, V = Max(o.Customer?.Rank, o.Other?.Rank) }),
        ["Max_of_a_reference_and_the_row"] = Select(
            q => q.Select(o => new { o.Id, V = (int?)Math.Max(o.Id, o.Customer!.Rank) }), o => new { o.Id, V = Max(o.Customer?.Rank, o.Id) }),
        ["Max_of_a_date_part"] = Select(q => q.Select(o => new { o.Id, V = (int?)Math.Max(o.Customer!.Since.Year, 5) }), o => new { o.Id, V = Max(o.Customer?.Since.Year, 5) }),
        ["Max_of_a_computed_value"] = Select(q => q.Select(o => new { o.Id, V = (int?)Math.Max(o.Customer!.Rank + 1, 5) }), o => new { o.Id, V = Max(o.Customer?.Rank + 1, 5) }),
        ["Max_in_a_computed_value"] = Select(q => q.Select(o => new { o.Id, V = (int?)(Math.Max(o.Customer!.Rank, 5) + 1) }), o => new { o.Id, V = Max(o.Customer?.Rank, 5) + 1 }),
        ["Max_or_a_default"] = Select(q => q.Select(o => new { o.Id, V = (int?)Math.Max(o.Customer!.Rank, 5) ?? -1 }), o => new { o.Id, V = Max(o.Customer?.Rank, 5) ?? -1 }),
        ["Max_after_a_null_check"] = Select(
            q => q.Select(o => new { o.Id, V = o.Customer == null ? 7 : Math.Max(o.Customer.Rank, 5) }), o => new { o.Id, V = Max(o.Customer?.Rank, 5) ?? 7 }),
        ["Max_of_a_null_checked_value"] = Select(
            q => q.Select(o => new { o.Id, V = Math.Max(o.Customer == null ? 7 : o.Customer.Rank, 5) }), o => new { o.Id, V = Math.Max(o.Customer?.Rank ?? 7, 5) }),
        ["Max_of_a_value_or_a_default"] = Select(
            q => q.Select(o => new { o.Id, V = Math.Max((int?)o.Home!.Number ?? 7, 5) }), o => new { o.Id, V = Math.Max(o.Home?.Number ?? 7, 5) }),
        ["Max_of_the_key"] = Select(q => q.Select(o => new { o.Id, V = (int?)Math.Max(o.Customer!.Id, 5) }), o => new { o.Id, V = Max(o.Customer?.Id, 5) }),
        ["Max_of_a_reference_of_a_reference"] = Select(
            q => q.Select(o => new { o.Id, V = (int?)Math.Max(o.Customer!.Parent!.Rank, 5) }), o => new { o.Id, V = Max(o.Customer?.Parent?.Rank, 5) }),
        ["Max_in_a_Min"] = Select(
            q => q.Select(o => new { o.Id, V = (int?)Math.Min(Math.Max(o.Customer!.Rank, 5), 9) }), o => new { o.Id, V = Max(o.Customer?.Rank, 5) }),
        ["Max_after_Distinct"] = Group(
            q => q.Select(o => new { Rank = (int?)o.Customer!.Rank }).Distinct().Select(x => new { V = (int?)Math.Max(x.Rank ?? 0, 5) }), x => x.Select(o => o.Customer?.Rank).Distinct().Select(v => new { V = Max(v ?? 0, 5) })),
        ["Max_of_a_time_in_utc"] = Select(
            q => q.Select(o => new { o.Id, V = (int?)Math.Max(o.Home!.At.UtcDateTime.Year, 5) }), o => new { o.Id, V = Max(o.Home?.At.UtcDateTime.Year, 5) }),
        ["Where_Max_of_a_time_in_utc"] = Filter(q => q.Where(o => Math.Max(o.Home!.At.UtcDateTime.Year, 5) == 5), _ => false),
        // The objects that these rows construct have the names of the elements, and are there.
        ["Max_in_an_object_after_Concat"] = (
            db => db.Customers.Select(c => new { c.Id, N = new { c.Rank } }).Concat(db.Customers.Select(c => new { c.Id, N = new { c.Rank } })).Where(x => Math.Max(x.N.Rank, 2) > 1)
                .Select(x => new { x.Id }).AsEnumerable().OrderBy(x => x.Id),
            _ => Fixture.Customers.Concat(Fixture.Customers).Select(c => new { c.Id }).OrderBy(x => x.Id)),
        ["Max_in_an_object_after_Distinct"] = (
            db => db.Customers.Select(c => new { N = new { c.Rank, c.Price } }).Distinct().Where(x => Math.Max(x.N.Rank, 2) > 1).Select(x => new { x.N.Rank }).AsEnumerable().OrderBy(x => x.Rank),
            _ => Fixture.Customers.Select(c => new { c.Rank }).OrderBy(x => x.Rank)),
        ["Sign_of_a_key"] = (
            db => db.Customers.GroupBy(c => new { c.Rank, c.Price }).Where(g => Math.Sign(g.Key.Rank) == 1).Select(g => new { g.Key.Rank }).AsEnumerable().OrderBy(x => x.Rank),
            _ => Fixture.Customers.Select(c => new { c.Rank }).OrderBy(x => x.Rank)),
        ["Max_of_a_key"] = Group(
            q => q.GroupBy(o => new { o.Id, o.Name }).Where(g => Math.Max(g.Key.Id, 2) > 1).Select(g => new { g.Key.Id }), x => x.Select(o => new { o.Id })),
        ["Max_of_a_condition_with_a_converted_bool"] = Select(
            q => q.Select(o => new { o.Id, V = (int?)Math.Max(o.Paid ? o.Home!.Number : 0, 5) }), o => new { o.Id, V = Max(o.Paid ? o.Home?.Number : 0, 5) }),
        ["Max_of_the_other_branch_of_a_converted_bool"] = Select(
            q => q.Select(o => new { o.Id, V = (int?)Math.Max(o.Paid ? 0 : o.Home!.Number, 5) }), o => new { o.Id, V = Max(o.Paid ? 0 : o.Home?.Number, 5) }),
        ["Max_or_a_default_in_a_key"] = Group(
            q => q.GroupBy(o => new { A = (int?)Math.Max(o.Home!.Number, 5) ?? -1, o.Name }).Select(g => new { g.Key, N = g.Count() }),
            x => x.GroupBy(o => new { A = Max(o.Home?.Number, 5) ?? -1, o.Name }).Select(g => new { g.Key, N = g.Count() })),
        ["Max_of_a_null_checked_value_in_a_key"] = Group(
            q => q.GroupBy(o => new { A = Math.Max(o.Home == null ? 0 : o.Home.Number, 2), o.Name }).Select(g => new { g.Key, N = g.Count() }),
            x => x.GroupBy(o => new { A = Math.Max(o.Home?.Number ?? 0, 2), o.Name }).Select(g => new { g.Key, N = g.Count() })),
        ["Max_of_a_value_checked_for_not_null_in_a_key"] = Group(
            q => q.GroupBy(o => new { A = Math.Max(o.Home != null ? o.Home.Number : 0, 2), o.Name }).Select(g => new { g.Key, N = g.Count() }),
            x => x.GroupBy(o => new { A = Math.Max(o.Home?.Number ?? 0, 2), o.Name }).Select(g => new { g.Key, N = g.Count() })),
        ["Max_of_a_value_or_a_default_in_a_key"] = Group(
            q => q.GroupBy(o => new { A = Math.Max((int?)o.Home!.Number ?? 7, 5), o.Name }).Select(g => new { g.Key, N = g.Count() }),
            x => x.GroupBy(o => new { A = Math.Max(o.Home?.Number ?? 7, 5), o.Name }).Select(g => new { g.Key, N = g.Count() })),
        ["Max_of_a_required_object_in_a_key"] = Group(
            q => q.GroupBy(o => new { A = Math.Max(o.Size.Width, 2), o.Name }).Select(g => new { g.Key, N = g.Count() }),
            x => x.GroupBy(o => new { A = Math.Max(o.Size.Width, 2), o.Name }).Select(g => new { g.Key, N = g.Count() })),
        ["Max_as_a_nullable_key"] = Group(
            q => q.GroupBy(o => (int?)Math.Max(o.Home!.Number, 5)).Select(g => new { g.Key, N = g.Count() }), x => x.GroupBy(o => Max(o.Home?.Number, 5)).Select(g => new { g.Key, N = g.Count() })),
        ["Order_by_Max"] = (
            db => db.Orders.OrderBy(o => Math.Max(o.Customer!.Rank, 1)).ThenBy(o => o.Id).Select(o => new { o.Id }),
            x => x.OrderBy(o => Max(o.Customer?.Rank, 1)).ThenBy(o => o.Id).Select(o => new { o.Id })),
        ["Max_selected_alone"] = Select(q => q.Select(o => (object?)(int?)Math.Max(o.Customer!.Rank, 5)), o => Max(o.Customer?.Rank, 5)),
        ["Min"] = Select(q => q.Select(o => new { o.Id, V = (int?)Math.Min(o.Customer!.Rank, 5) }), o => new { o.Id, V = o.Customer?.Rank }),
        ["Min_owned"] = Select(q => q.Select(o => new { o.Id, V = (int?)Math.Min(o.Home!.Number, 5) }), o => new { o.Id, V = o.Home?.Number }),
        ["Sign"] = Select(q => q.Select(o => new { o.Id, V = (int?)Math.Sign(o.Customer!.Rank) }), o => new { o.Id, V = Sign(o.Customer?.Rank) }),
        ["Sign_of_a_decimal"] = Select(q => q.Select(o => new { o.Id, V = (int?)Math.Sign(o.Customer!.Price) }), o => new { o.Id, V = Sign(o.Customer?.Rank) }),
        ["Sign_owned"] = Select(q => q.Select(o => new { o.Id, V = (int?)Math.Sign(o.Home!.Number) }), o => new { o.Id, V = Sign(o.Home?.Number) }),
        ["Where_Max"] = Filter(q => q.Where(o => Math.Max(o.Customer!.Rank, 5) == 5), o => Max(o.Customer?.Rank, 5) == 5),
        ["Where_Max_not_equal"] = Filter(q => q.Where(o => Math.Max(o.Customer!.Rank, 5) != 5), o => Max(o.Customer?.Rank, 5) != 5),
        ["Where_Max_less"] = Filter(q => q.Where(o => Math.Max(o.Customer!.Rank, 5) < 6), o => Max(o.Customer?.Rank, 5) < 6),
        ["Where_Max_owned"] = Filter(q => q.Where(o => Math.Max(o.Home!.Number, 5) == 5), o => Max(o.Home?.Number, 5) == 5),
        ["Where_Max_owned_less"] = Filter(q => q.Where(o => Math.Max(o.Home!.Number, 5) < 6), o => Max(o.Home?.Number, 5) < 6),
        ["Where_Min"] = Filter(q => q.Where(o => Math.Min(o.Customer!.Rank, 5) > 0), o => o.Customer?.Rank > 0),
        ["Where_Sign"] = Filter(q => q.Where(o => Math.Sign(o.Customer!.Rank) == -1), _ => false),
        ["Where_Sign_owned"] = Filter(q => q.Where(o => Math.Sign(o.Home!.Number) == -1), _ => false),
        ["Where_Sign_less"] = Filter(q => q.Where(o => Math.Sign(o.Home!.Number) < 1), o => Sign(o.Home?.Number) < 1),
        ["Left_join_Max"] = (
            db => from o in db.Orders
                  join c in db.Customers on o.CustomerId equals c.Id into customers
                  from c in customers.DefaultIfEmpty()
                  orderby o.Id
                  select new { o.Id, V = (int?)Math.Max(c.Rank, 5), S = (int?)Math.Sign(c.Rank) },
            x => x.Select(o => new { o.Id, V = Max(o.Customer?.Rank, 5), S = Sign(o.Customer?.Rank) })),

        // The Value of a required value that was cast to a nullable, in a nested object that the client constructs (#592)
        ["Nested_date_part"] = Select(
            q => q.Select(o => (DateTime?)o.Home!.Since).Select(x => new { r = x, L = new { r = (int?)x!.Value.Year } }), o => new { r = o.Home?.Since, L = new { r = o.Home?.Since.Year } }),
        ["Nested_date"] = Select(
            q => q.Select(o => (DateTime?)o.Home!.Since).Select(x => new { r = x, L = new { r = (DateTime?)x!.Value.Date } }), o => new { r = o.Home?.Since, L = new { r = o.Home?.Since.Date } }),
        ["Nested_date_part_of_a_member"] = Select(
            q => q.Select(o => new { D = (DateTime?)o.Home!.Since }).Select(x => new { r = x.D, L = new { r = (int?)x.D!.Value.Year } }),
            o => new { r = o.Home?.Since, L = new { r = o.Home?.Since.Year } }),
        ["Nested_sum"] = Select(
            q => q.Select(o => (int?)o.Home!.Number).Select(x => new { r = x, L = new { r = (int?)(x!.Value + 1) } }), o => new { r = o.Home?.Number, L = new { r = o.Home?.Number + 1 } }),
        ["Nested_Math"] = Select(
            q => q.Select(o => (int?)o.Home!.Number).Select(x => new { r = x, L = new { r = (int?)Math.Abs(x!.Value) } }), o => new { r = o.Home?.Number, L = new { r = o.Home?.Number } }),
        ["Nested_Max"] = Select(
            q => q.Select(o => (int?)o.Home!.Number).Select(x => new { r = x, L = new { r = (int?)Math.Max(x!.Value, 5) } }), o => new { r = o.Home?.Number, L = new { r = Max(o.Home?.Number, 5) } }),
        ["Nested_value_of_a_wider_cast"] = Select(
            q => q.Select(o => (long?)o.Home!.Number).Select(x => new { r = x, L = new { r = (long?)(x!.Value + 1) } }),
            o => new { r = (long?)o.Home?.Number, L = new { r = (long?)o.Home?.Number + 1 } }),
        ["Nested_value_of_a_computed_value"] = Select(
            q => q.Select(o => (int?)(o.Home!.Number + 1)).Select(x => new { r = x, L = new { r = (int?)(x!.Value * 2) } }),
            o => new { r = o.Home?.Number + 1, L = new { r = (o.Home?.Number + 1) * 2 } }),
        ["Nested_condition"] = Select(
            q => q.Select(o => (int?)o.Home!.Number).Select(x => new { r = x, L = new { r = x!.Value < 4 ? 1 : 0 } }), o => new { r = o.Home?.Number, L = new { r = o.Home?.Number < 4 ? 1 : 0 } }),
    };

    private static int? Max(int? a, int? b) => a is { } x && b is { } y ? Math.Max(x, y) : null;

    private static int? Sign(int? a) => a is { } x ? Math.Sign(x) : null;

    private static (Func<Db, IEnumerable<object?>>, Func<List<Order>, IEnumerable<object?>>) Filter(Func<IQueryable<Order>, IQueryable<Order>> query, Func<Order, bool> expected)
        => (db => query(db.Orders).OrderBy(o => o.Id).Select(o => o.Id).AsEnumerable().Select(i => (object?)i), x => x.Where(expected).Select(o => (object?)o.Id));

    public static TheoryData<string, MongoQueryProvider> Cases
    {
        get
        {
            var cases = new TheoryData<string, MongoQueryProvider>();
            foreach (var name in Queries.Keys)
            {
                cases.Add(name, MongoQueryProvider.NativeOnly);
                cases.Add(name, MongoQueryProvider.Native);
            }

            return cases;
        }
    }

    [Theory, MemberData(nameof(Cases))]
    public void Matches_the_query_over_objects(string name, MongoQueryProvider mode)
    {
        using var db = fixture.Create(mode);
        var (query, expected) = Queries[name];
        Assert.Equal(expected(Fixture.Orders), query(db));
    }

    private static readonly TimeSpan Day = TimeSpan.FromDays(1);
    private static int _two = 2;

    // Computed from values of a reference, of an object that it owns, and of an object that the order owns, any of which can be missing (#545)
    private static readonly Dictionary<string, (LambdaExpression Value, Func<Order, object?> Expected)> ComputedValues = new()
    {
        ["Date_part"] = Value(o => (int?)o.Customer!.Since.Year, o => o.Customer?.Since.Year),
        ["Date_part_owned"] = Value(o => (int?)o.Home!.Since.Year, o => o.Home?.Since.Year),
        ["Date_part_owned_by_the_reference"] = Value(o => (int?)o.Customer!.Home!.Since.Year, o => o.Customer?.Home?.Since.Year),
        ["Date_part_of_a_reference_of_a_reference"] = Value(o => (int?)o.Customer!.Parent!.Since.Year, o => o.Customer?.Parent?.Since.Year),
        ["Date_part_after_a_null_check"] = Value(o => o.Customer == null ? null : (int?)o.Customer.Since.Year, o => o.Customer?.Since.Year),
        ["Date"] = Value(o => (DateTime?)o.Customer!.Since.AddDays(1).Date, o => o.Customer?.Since.AddDays(1).Date),
        ["Date_owned"] = Value(o => (DateTime?)o.Home!.Since.AddDays(1), o => o.Home?.Since.AddDays(1)),
        ["Day_of_the_week"] = Value(o => (DayOfWeek?)o.Home!.Since.DayOfWeek, o => o.Home?.Since.DayOfWeek),
        ["Date_part_or_a_default"] = Value(o => (int?)o.Customer!.Since.Year ?? -1, o => o.Customer?.Since.Year ?? -1),
        ["Date_part_owned_or_a_default"] = Value(o => (int?)o.Home!.Since.Year ?? -1, o => o.Home?.Since.Year ?? -1),
        ["Math"] = Value(o => (int?)Math.Abs(o.Customer!.Rank), o => o.Customer?.Rank),
        ["Math_owned"] = Value(o => (int?)Math.Abs(o.Home!.Number), o => o.Home?.Number),
        ["Math_with_a_constant"] = Value(o => (int?)(Math.Abs(o.Customer!.Rank) + 1), o => o.Customer?.Rank + 1),
        ["Text"] = Value(o => "r" + o.Customer!.Rank, o => "r" + o.Customer?.Rank),
        ["Text_owned"] = Value(o => "r" + o.Home!.Number, o => "r" + o.Home?.Number),
        ["Text_of_two_values"] = Value(o => o.Customer!.Rank + "-" + o.Home!.Number, o => o.Customer?.Rank + "-" + o.Home?.Number),
        ["Text_with_a_date_part"] = Value(o => "r" + o.Home!.Since.Year, o => "r" + o.Home?.Since.Year),
        ["Text_of_a_number"] = Value(o => o.Customer!.Rank.ToString(), o => o.Customer?.Rank.ToString()),
        ["Text_of_an_enum"] = Value(o => o.Customer!.Level.ToString(), o => o.Customer?.Level.ToString()),
        ["Condition"] = Value(o => o.Customer!.Active ? (int?)o.Customer.Rank : null, o => o.Customer?.Active == true ? o.Customer.Rank : null),
        ["Condition_with_a_comparison"] = Value(o => o.Customer!.Rank < 2 ? "low" : "other", o => o.Customer?.Rank < 2 ? "low" : "other"),
        ["Condition_with_a_comparison_owned"] = Value(o => o.Home!.Number < 2 ? "low" : "other", o => o.Home?.Number < 2 ? "low" : "other"),
        ["Condition_with_an_enum"] = Value(o => o.Customer!.Level == Level.Low ? 1 : 0, o => o.Customer?.Level == Level.Low ? 1 : 0),
        ["Condition_with_two_tests"] = Value(o => o.Customer!.Active || o.Customer.Rank > 1 ? 1 : 0, o => o.Customer?.Active == true || o.Customer?.Rank > 1 ? 1 : 0),
        ["Condition_inside_the_cast"] = Value(o => (int?)(o.Home!.Number < 4 ? o.Home.Number : 9), o => o.Home?.Number < 4 ? o.Home.Number : 9),
        ["Date_plus_a_constant"] = Value(o => (DateTime?)(o.Customer!.Since + TimeSpan.FromDays(1)), o => o.Customer?.Since + TimeSpan.FromDays(1)),
        ["Date_plus_a_constant_owned"] = Value(o => (DateTime?)(o.Home!.Since + TimeSpan.FromDays(1)), o => o.Home?.Since + TimeSpan.FromDays(1)),
        ["Date_plus_a_variable"] = Value(o => (DateTime?)(o.Home!.Since + Day), o => o.Home?.Since + Day),
        ["Constructed_date"] = Value(o => (DateTime?)new DateTime(o.Customer!.Since.Year, 1, 1), o => o.Customer is null ? null : new DateTime(o.Customer.Since.Year, 1, 1)),
        ["Constructed_date_owned"] = Value(o => (DateTime?)new DateTime(o.Home!.Since.Year, 1, 1), o => o.Home is null ? null : new DateTime(o.Home.Since.Year, 1, 1)),
        ["Number_plus_a_variable"] = Value(o => (int?)(o.Customer!.Rank + _two), o => o.Customer?.Rank + 2),
        ["Number_plus_a_variable_owned"] = Value(o => (int?)(o.Home!.Number + _two), o => o.Home?.Number + 2),
        ["Condition_with_a_variable"] = Value(o => o.Customer!.Rank < _two ? "low" : "other", o => o.Customer?.Rank < 2 ? "low" : "other"),
        ["Complement"] = Value(o => (int?)~o.Customer!.Rank, o => ~o.Customer?.Rank),
        ["Value_after_a_null_check"] = Value(
            o => o.Customer!.ParentId != null ? (int?)o.Customer.ParentId.Value : null, o => o.Customer?.ParentId),
        ["Value_as_another_number"] = Value(o => (long?)o.Customer!.ParentId!.Value, o => (long?)o.Customer?.ParentId),
        ["Value_after_a_null_check_computed"] = Value(
            o => o.Customer!.ParentId != null ? (int?)(o.Customer.ParentId.Value + 1) : null, o => o.Customer?.ParentId + 1),
        ["Equal_texts"] = Value(o => o.Customer!.Name!.Equals(o.Customer.Code) ? 1 : 0, o => Equals(o.Customer?.Name, o.Customer?.Code) ? 1 : 0),
        ["Text_less_than_another"] = Value(o => o.Customer!.Name!.CompareTo("c2") < 0 ? 1 : 0, o => string.Compare(o.Customer?.Name, "c2") < 0 ? 1 : 0),
        ["Condition_with_a_part_of_a_text"] = Value(o => o.Customer!.Name!.StartsWith("c1") ? 1 : 0, o => o.Customer?.Name?.StartsWith("c1") == true ? 1 : 0)
    };

    public static TheoryData<string, bool, MongoQueryProvider> ComputedCases
    {
        get
        {
            var cases = new TheoryData<string, bool, MongoQueryProvider>();
            foreach (var name in ComputedValues.Keys)
            {
                foreach (var besideTheEntity in new[] { false, true })
                {
                    cases.Add(name, besideTheEntity, MongoQueryProvider.NativeOnly);
                    cases.Add(name, besideTheEntity, MongoQueryProvider.Native);
                }
            }

            return cases;
        }
    }

    [Theory, MemberData(nameof(ComputedCases))]
    public void A_computed_value_matches_the_query_over_objects(string name, bool besideTheEntity, MongoQueryProvider mode)
    {
        using var db = fixture.Create(mode);
        var (value, expected) = ComputedValues[name];
        var read = typeof(MissingReferenceValueTests).GetMethod(nameof(ReadComputed), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        Assert.Equal(Fixture.Orders.Select(expected), (IEnumerable<object?>)read.MakeGenericMethod(value.ReturnType).Invoke(null, [db, value, besideTheEntity])!);
    }

    // `new Row<T>(o.Name, value)` or `new Tuple<Order, T>(o, value)`
    private static List<object?> ReadComputed<T>(Db db, Expression<Func<Order, T>> value, bool besideTheEntity)
    {
        var order = value.Parameters[0];
        var orders = db.Orders.OrderBy(o => o.Id);
        return besideTheEntity
            ? orders.Select(Expression.Lambda<Func<Order, Tuple<Order, T>>>(Expression.New(typeof(Tuple<Order, T>).GetConstructors()[0], order, value.Body), order))
                .AsEnumerable().Select(r => (object?)r.Item2).ToList()
            : orders.Select(Expression.Lambda<Func<Order, Row<T>>>(
                    Expression.New(typeof(Row<T>).GetConstructor([typeof(string), typeof(T)])!, Expression.Property(order, nameof(Order.Name)), value.Body), order))
                .AsEnumerable().Select(r => (object?)r.Value).ToList();
    }

    [Fact]
    public void Computed_values_of_the_row_itself_are_unchanged()
    {
        using var db = fixture.Create(MongoQueryProvider.NativeOnly);
        var day = TimeSpan.FromDays(1);
        Assert.Equal(
            Fixture.Customers.Select(c => new { A = c.Since + TimeSpan.FromDays(1), B = c.Since - day, C = (c.Since - TimeSpan.FromDays(1)).Year.ToString(), D = ~c.Rank, E = new DateTime(c.Since.Year, 1, 1) }),
            db.Customers.OrderBy(c => c.Id).Select(c => new { A = c.Since + TimeSpan.FromDays(1), B = c.Since - day, C = (c.Since - TimeSpan.FromDays(1)).Year.ToString(), D = ~c.Rank, E = new DateTime(c.Since.Year, 1, 1) }));
    }

    // As the entity has it
    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void A_stored_null_of_a_required_value_is_its_default(MongoQueryProvider mode)
    {
        using var db = fixture.Create(mode);
        var incomplete = db.Incomplete.Where(i => i.Home != null);
        Assert.Equal(0, incomplete.Single().Home!.Number);
        Assert.Equal(0, incomplete.Select(i => new Tuple<Incomplete, int?>(i, (int?)i.Home!.Number)).Single().Item2);
        Assert.Equal(1, incomplete.Select(i => new Tuple<Incomplete, int?>(i, (int?)(i.Home!.Number + 1))).Single().Item2);
        Assert.Equal("r0", incomplete.Select(i => new Tuple<Incomplete, string>(i, "r" + i.Home!.Number)).Single().Item2);
        Assert.Equal("other", incomplete.Select(i => new Tuple<Incomplete, string>(i, i.Home!.Number > 0 ? "more" : "other")).Single().Item2);
    }

    [Fact]
    public void An_argument_is_not_evaluated_for_a_null_text()
    {
        using var db = fixture.Create(MongoQueryProvider.NativeOnly);
        Assert.Equal(
            [null, null],
            db.Orders.Where(o => o.Name == null || o.Id == 3).OrderByDescending(o => o.Id).Select(o => new Tuple<Order, int?>(o, (int?)o.Customer!.Name!.IndexOf("n", 0 / (o.Id - o.Id))))
                .AsEnumerable().Select(r => r.Item2));
    }

    [Fact]
    public void A_value_that_cannot_be_null_throws()
    {
        foreach (var mode in new[] { MongoQueryProvider.NativeOnly, MongoQueryProvider.Native })
        {
            using var db = fixture.Create(mode);
            Throws(() => db.Orders.Select(o => new Row<int>(o.Name, o.Customer!.Rank)).ToList());
            Throws(() => db.Orders.Select(o => new Row<int>(o.Name, o.Customer!.Rank + 1)).ToList());
            Throws(() => db.Orders.Select(o => new Row<Level>(o.Name, o.Customer!.Level)).ToList());
            Throws(() => db.Orders.Select(o => new Row<int>(o.Name, o.Customer!.Home!.Number)).ToList());
            Throws(() => db.Orders.Select(o => new Row<int>(o.Name, o.Customer!.Since.Year)).ToList());
            Throws(() => db.Orders.Select(o => new Row<int>(o.Name, Math.Abs(o.Customer!.Rank))).ToList());
            Throws(() => db.Orders.Select(o => new Tuple<Order, int>(o, o.Home!.Since.Year)).ToList());
            Throws(() => db.Orders.Select(o => new Tuple<Order, int>(o, o.Home!.Number + 1)).ToList());
            Throws(() => db.Orders.Select(o => new Tuple<Order, int?>(o, (int?)(o.CustomerId!.Value + 1))).ToList());
            Throws(() => db.Orders.Select(o => new { o.Id, V = Math.Max(o.Customer!.Rank, 5) }).ToList());
            Throws(() => db.Orders.Select(o => new { o.Id, V = Math.Max(o.Home!.Number, 5) }).ToList());
            Throws(() => db.Orders.Select(o => new { o.Id, V = Math.Sign(o.Home!.Number) }).ToList());
            Throws(() => db.Orders.GroupBy(o => Math.Max(o.Home!.Number, 5)).Select(g => new { g.Key, N = g.Count() }).ToList());
            Throws(() => db.Orders.GroupBy(o => o.Placed.AddDays(Math.Max(o.Home!.Number, 1)).Day).Select(g => new { g.Key, N = g.Count() }).ToList());
            // $bitNot needs MongoDB 6.3.
            if (fixture.TestServer.SupportsBitwiseOperators)
            {
                Throws(() => db.Orders.GroupBy(o => ~Math.Max(o.Home!.Number, 5)).Select(g => new { g.Key, N = g.Count() }).ToList());
            }

            Throws(() => db.Orders.Select(o => (int?)o.Home!.Number).Select(x => new { r = x, L = new { r = x!.Value + 1 } }).ToList());
        }

        static void Throws(Func<object> query)
            => Assert.IsNotType<NativeTranslationNotSupportedException>(Assert.Throws<InvalidOperationException>(query));
    }

    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void A_required_value_that_a_document_lacks_is_null_in_a_nullable_member_of_the_key(MongoQueryProvider mode)
    {
        using var db = fixture.Create(mode);
        Assert.Null(Assert.Single(db.Incomplete.Where(o => o.Home == null).GroupBy(o => new { L = (Level?)o.Level }).Select(g => g.Key).ToList()).L);
        Assert.Null(Assert.Single(db.Incomplete.Where(o => o.Home == null).GroupBy(o => new { o.Code }).Select(g => g.Key).ToList()).Code);
        Assert.Null(Assert.Single(db.Incomplete.Where(o => o.Home == null).GroupBy(o => new { o.Code }).Select(g => g.Key.Code).ToList()));
    }

    // The object is there, so the operator gets what it did before: $max skips the value that the document lacks.
    [Theory]
    [InlineData(MongoQueryProvider.NativeOnly)]
    [InlineData(MongoQueryProvider.Native)]
    public void Max_of_a_required_value_that_a_document_lacks_is_the_other_value(MongoQueryProvider mode)
    {
        using var db = fixture.Create(mode);
        var rows = db.Incomplete.OrderBy(o => o.Id);
        Assert.Equal([null, 5], rows.Select(o => new { V = (int?)Math.Max(o.Home!.Number, 5) }).AsEnumerable().Select(r => r.V));
        Assert.Equal([null, 5], rows.Select(o => new { V = (int?)Math.Max(o.Id > 0 ? o.Home!.Number : 0, 5) }).AsEnumerable().Select(r => r.V));
        Assert.Equal([5, 5], rows.Select(o => new { V = (int?)Math.Max(o.Id < 0 ? o.Home!.Number : 0, 5) }).AsEnumerable().Select(r => r.V));
    }

    private static (Func<Db, IEnumerable<object?>>, Func<List<Order>, IEnumerable<object?>>) Select(
        Func<IQueryable<Order>, IEnumerable<object?>> query, Func<Order, object?> expected)
        => (db => query(db.Orders.OrderBy(o => o.Id)), x => x.Select(expected));

    private static (Func<Db, IEnumerable<object?>>, Func<List<Order>, IEnumerable<object?>>) Group(
        Func<IQueryable<Order>, IEnumerable<object?>> query, Func<List<Order>, IEnumerable<object?>> expected)
        => (db => query(db.Orders).AsEnumerable().OrderBy(r => r!.ToString(), StringComparer.Ordinal), x => expected(x).OrderBy(r => r!.ToString(), StringComparer.Ordinal));

    private static (LambdaExpression, Func<Order, object?>) Value<T>(Expression<Func<Order, T>> value, Func<Order, object?> expected)
        => (value, expected);

    public record Row<T>(string? Name, T Value);

    public enum Level { Low, High }

    public class Home
    {
        public int Number { get; set; }
        public DateTime Since { get; set; } = new(2019, 5, 6, 0, 0, 0, DateTimeKind.Utc);
        public DateTimeOffset At { get; set; } = new(2018, 5, 6, 7, 0, 0, TimeSpan.Zero);
    }

    public class Customer
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public int Rank { get; set; }
        public Level Level { get; set; }
        public bool Active { get; set; }
        public DateTime Since { get; set; }
        public DateTime Local { get; set; }
        public decimal Price { get; set; }
        public string Code { get; set; } = "";
        public Home? Home { get; set; }
        public int? ParentId { get; set; }
        public Customer? Parent { get; set; }
    }

    public class Order
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public Home? Home { get; set; }
        public Size Size { get; set; } = new();
        public bool Paid { get; set; }
        public DateTime Placed { get; set; } = new(2020, 3, 4, 0, 0, 0, DateTimeKind.Utc);
        public int? CustomerId { get; set; }
        public Customer? Customer { get; set; }
        public int? OtherId { get; set; }
        public Customer? Other { get; set; }
    }

    public class Size
    {
        public int Width { get; set; } = 3;
    }

    public class Incomplete
    {
        public int Id { get; set; }
        public Level Level { get; set; }
        public string Code { get; set; } = "";
        public Home? Home { get; set; }
    }

    public class Db(DbContextOptions<Db> options) : DbContext(options)
    {
        public DbSet<Order> Orders { get; set; } = null!;
        public DbSet<Customer> Customers { get; set; } = null!;
        public DbSet<Incomplete> Incomplete { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Order>(b =>
            {
                b.Property(o => o.Id).ValueGeneratedNever();
                b.OwnsOne(o => o.Home);
                b.OwnsOne(o => o.Size);
                b.Navigation(o => o.Size).IsRequired();
                b.Property(o => o.Paid).HasConversion<string>();
                b.HasOne(o => o.Customer).WithMany().HasForeignKey(o => o.CustomerId);
                b.HasOne(o => o.Other).WithMany().HasForeignKey(o => o.OtherId);
            });
            modelBuilder.Entity<Incomplete>(b =>
            {
                b.OwnsOne(o => o.Home);
                b.Property(o => o.Level).HasConversion<string>();
                b.Property(o => o.Code).HasConversion(v => "#" + v, v => v.Substring(1));
            });
            modelBuilder.Entity<Customer>(b =>
            {
                b.Property(c => c.Id).ValueGeneratedNever();
                b.Property(c => c.Level).HasConversion<string>();
                b.Property(c => c.Code).HasConversion(v => "#" + v, v => v.Substring(1));
                b.Property(c => c.Local).HasDateTimeKind(DateTimeKind.Local);
                b.OwnsOne(c => c.Home);
                b.HasOne(c => c.Parent).WithMany().HasForeignKey(c => c.ParentId);
            });
        }
    }

    public class Fixture : TemporaryDatabaseFixture
    {
        public static List<Customer> Customers => Orders.Select(o => o.Customer).OfType<Customer>().DistinctBy(c => c.Id).OrderBy(c => c.Id).ToList();

        public static List<Order> Orders
        {
            get
            {
                var first = Create(1, null, new() { Number = 5 });
                var second = Create(2, first, null);
                return
                [
                    new() { Id = 1, Name = "a", Paid = true, Customer = first, CustomerId = 1, Other = second, OtherId = 2, Home = new() { Number = 3 } },
                    new() { Id = 2, Name = "b", Paid = true, Customer = second, CustomerId = 2 },
                    new() { Id = 3, Name = "c", Other = first, OtherId = 1 },
                    new() { Id = 4 },
                    new() { Id = 5, Name = "a", Customer = first, CustomerId = 1, Home = new() }
                ];

                static Customer Create(int n, Customer? parent, Home? home)
                    => new()
                    {
                        Id = n, Name = "c" + n, Rank = n, Level = n == 1 ? Level.High : Level.Low, Active = n == 1, Price = n + 0.5m, Code = "x" + n, Home = home,
                        Since = new DateTime(2020, 1, n, 0, 0, 0, DateTimeKind.Utc), Local = new DateTime(2020, 1, n, 0, 0, 0, DateTimeKind.Local), Parent = parent, ParentId = parent?.Id
                    };
            }
        }

        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();
            await using var db = Create(MongoQueryProvider.NativeOnly);
            db.AddRange(Orders);
            await db.SaveChangesAsync();
            var time = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var at = new BsonDocument { ["DateTime"] = time, ["Ticks"] = time.Ticks, ["Offset"] = 0 };
            await MongoDatabase.GetCollection<BsonDocument>("Incomplete").InsertManyAsync(
            [
                new() { ["_id"] = 1 },
                new() { ["_id"] = 2, ["Level"] = "Low", ["Code"] = "#x", ["Home"] = new BsonDocument { ["Number"] = BsonNull.Value, ["Since"] = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), ["At"] = at } }
            ]);
        }

        public Db Create(MongoQueryProvider mode)
            => new(new DbContextOptionsBuilder<Db>()
                .UseMongoDB(Client, MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(mode))
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
    }
}
