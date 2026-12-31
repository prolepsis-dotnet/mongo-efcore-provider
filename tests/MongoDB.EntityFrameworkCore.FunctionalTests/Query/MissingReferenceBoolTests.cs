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
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

/// <summary>
/// Conditions over a <c>bool</c> of a reference that is not there (#404). It is null, and C#'s lifted operators say what follows from that, so each
/// result is compared with the same query over objects, written with <c>?.</c>.
/// </summary>
public class MissingReferenceBoolTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private static readonly Dictionary<string, (Func<Db, IEnumerable<object?>> Query, Func<List<Order>, IEnumerable<object?>> Expected)> Shapes = new()
    {
        ["not"] = Where(x => x.Where(o => !o.Customer!.Active), o => !o.Customer?.Active == true),
        ["not_EF_Property"] = Where(x => x.Where(o => !EF.Property<bool>(o.Customer!, "Active")), o => !o.Customer?.Active == true),
        ["not_converted"] = Where(x => x.Where(o => !o.Customer!.Checked), o => !o.Customer?.Checked == true),

        // Conditionals
        ["conditional"] = Where(x => x.Where(o => o.Total > 3 ? !o.Customer!.Active : o.Flag), o => o.Total > 3 ? !o.Customer?.Active == true : o.Flag),
        ["not_conditional"] = Where(x => x.Where(o => !(o.Total > 3 ? o.Customer!.Active : o.Flag)), o => !(o.Total > 3 ? o.Customer?.Active : o.Flag) == true),
        ["not_conditional_guarded"] = Where(x => x.Where(o => !(o.Customer != null ? o.Customer.Active : false)), o => !(o.Customer != null ? o.Customer.Active : false)),
        ["not_member_of_conditional"] = Where(x => x.Where(o => !(o.Customer != null ? o.Customer : o.Other)!.Active), o => !(o.Customer ?? o.Other)?.Active == true),

        // Operators that evaluate both sides
        ["and"] = Where(x => x.Where(o => !o.Customer!.Active & o.Total > 3), o => (!o.Customer?.Active & o.Total > 3) == true),
        ["not_and"] = Where(x => x.Where(o => !(o.Customer!.Active & o.Flag)), o => !(o.Customer?.Active & o.Flag) == true),
        ["not_or"] = Where(x => x.Where(o => !(o.Customer!.Active | o.Flag)), o => !(o.Customer?.Active | o.Flag) == true),
        ["exclusive_or"] = Where(x => x.Where(o => o.Customer!.Active ^ o.Flag), o => (o.Customer?.Active ^ o.Flag) == true),
        ["not_exclusive_or"] = Where(x => x.Where(o => !(o.Customer!.Active ^ o.Flag)), o => !(o.Customer?.Active ^ o.Flag) == true),
        ["exclusive_or_of_references"] = Where(x => x.Where(o => o.Customer!.Active ^ o.Other!.Active), o => (o.Customer?.Active ^ o.Other?.Active) == true),

        // Comparisons, where null equals only null
        ["equal"] = Where(x => x.Where(o => o.Customer!.Active == o.Flag), o => o.Customer?.Active == o.Flag),
        ["equal_references"] = Where(x => x.Where(o => o.Customer!.Active == o.Other!.Active), o => o.Customer?.Active == o.Other?.Active),
        ["not_equal"] = Where(x => x.Where(o => o.Customer!.Active != o.Flag), o => o.Customer?.Active != o.Flag),
        ["negation_of_equal"] = Where(x => x.Where(o => !(o.Customer!.Active == o.Flag)), o => !(o.Customer?.Active == o.Flag)),
        ["equal_false"] = Where(x => x.Where(o => o.Customer!.Active == false), o => o.Customer?.Active == false),
        ["negated_equal"] = Where(x => x.Where(o => !o.Customer!.Active == o.Flag), o => !o.Customer?.Active == o.Flag),
        ["negated_not_equal"] = Where(x => x.Where(o => !o.Customer!.Active != o.Flag), o => !o.Customer?.Active != o.Flag),
        ["negated_equal_true"] = Where(x => x.Where(o => !o.Customer!.Active == true), o => !o.Customer?.Active == true),
        ["negated_equal_parameter"] = Where(x => { var no = false; return x.Where(o => !o.Customer!.Active == no); }, o => !o.Customer?.Active == false),
        ["negated_not_equal_parameter"] = Where(x => { var yes = true; return x.Where(o => !o.Customer!.Active != yes); }, o => !o.Customer?.Active != true),
        ["negated_equal_comparison"] = Where(x => x.Where(o => !o.Customer!.Active == (o.Total > 3)), o => !o.Customer?.Active == o.Total > 3),
        ["negated_equal_negated"] = Where(x => x.Where(o => !o.Customer!.Active == !o.Other!.Active), o => !o.Customer?.Active == !o.Other?.Active),
        ["negated_not_equal_negated"] = Where(x => x.Where(o => !o.Customer!.Active != !o.Other!.Active), o => !o.Customer?.Active != !o.Other?.Active),
        ["or_equal_false"] = Where(x => x.Where(o => (o.Customer!.Active || o.Flag) == false), o => (o.Customer?.Active | o.Flag) == false),
        ["or_equal_or"] = Where(x => x.Where(o => (o.Customer!.Active || o.Flag) == (o.Other!.Active || o.Flag)), o => (o.Customer?.Active | o.Flag) == (o.Other?.Active | o.Flag)),
        ["or_not_equal_or"] = Where(x => x.Where(o => (o.Customer!.Active || o.Flag) != (o.Other!.Active || o.Flag)), o => (o.Customer?.Active | o.Flag) != (o.Other?.Active | o.Flag)),

        // Only a missing customer counts, not one without the object or of another type: those are read as in a query over customers.
        ["not_owned"] = Where(x => x.Where(o => !o.Customer!.Home!.Open), o => o.Customer != null && o.Customer.Home?.Open != true),
        ["not_downcast"] = Where(x => x.Where(o => !((Vip)o.Customer!).Gold), o => o.Customer != null && (o.Customer as Vip)?.Gold != true),

        // Values
        ["select_or"] = Select(x => x.Select(o => (object?)(bool?)(!o.Customer!.Active || o.Total > 3)), o => !o.Customer?.Active | o.Total > 3),
        ["select_member_or"] = Select(x => x.Select(o => new { V = (bool?)(!o.Customer!.Active || o.Total > 3) }).AsEnumerable().Select(v => (object?)v.V), o => !o.Customer?.Active | o.Total > 3),
        ["select_not_and"] = Select(x => x.Select(o => (object?)(bool?)!(o.Customer!.Active && o.Total > 3)), o => !(o.Customer?.Active & o.Total > 3)),
        ["select_plain_or"] = Select(x => x.Select(o => (object?)(bool?)(o.Customer!.Active || o.Total > 3)), o => o.Customer?.Active | o.Total > 3),
        ["select_present_or"] = (
            db => db.Orders.Where(o => o.Customer != null).OrderBy(o => o.Id).Select(o => new { V = !o.Customer!.Active || o.Total > 3 }).AsEnumerable().Select(v => (object?)v.V),
            x => x.Where(o => o.Customer != null).Select(o => (object?)(!o.Customer!.Active || o.Total > 3))),
        ["select_conditional_or"] = Select(x => x.Select(o => !o.Customer!.Active || o.Total > 3 ? "no" : "other"), o => (!o.Customer?.Active | o.Total > 3) == true ? "no" : "other"),
        ["select_nested_conditional"] = Select(x => x.Select(o => o.Total > 3 ? !o.Customer!.Active ? "no" : "other" : "low"), o => o.Total > 3 ? !o.Customer?.Active == true ? "no" : "other" : "low"),
        ["order_by_or"] = (
            db => db.Orders.OrderBy(o => !o.Customer!.Active || o.Total > 3).ThenBy(o => o.Id).Select(o => (object?)o.Id),
            x => x.OrderBy(o => !o.Customer?.Active | o.Total > 3).ThenBy(o => o.Id).Select(o => (object?)o.Id)),

        // The text of a condition that is null is empty (#589), whatever type holds it.
        ["text_not"] = Select(x => x.Select(o => "r" + !o.Customer!.Active), o => "r" + !o.Customer?.Active),
        ["text_not_member"] = Select(x => x.Select(o => new { o.Id, V = "r" + !o.Customer!.Active }).AsEnumerable().Select(v => (object?)v.V), o => "r" + !o.Customer?.Active),
        ["text_not_record"] = Select(x => x.Select(o => new TextRow(o.Id, "r" + !o.Customer!.Active)).AsEnumerable().Select(v => (object?)v.Value), o => "r" + !o.Customer?.Active),
        ["text_plain"] = Select(x => x.Select(o => "r" + o.Customer!.Active), o => "r" + o.Customer?.Active),
        ["text_plain_member"] = Select(x => x.Select(o => new { o.Id, V = "r" + o.Customer!.Active }).AsEnumerable().Select(v => (object?)v.V), o => "r" + o.Customer?.Active),
        ["text_plain_record"] = Select(x => x.Select(o => new TextRow(o.Id, "r" + o.Customer!.Active)).AsEnumerable().Select(v => (object?)v.Value), o => "r" + o.Customer?.Active),
        ["text_not_first"] = Select(x => x.Select(o => !o.Customer!.Active + "r"), o => !o.Customer?.Active + "r"),
        ["text_not_first_member"] = Select(x => x.Select(o => new { o.Id, V = !o.Customer!.Active + "r" }).AsEnumerable().Select(v => (object?)v.V), o => !o.Customer?.Active + "r"),
        ["text_not_first_record"] = Select(x => x.Select(o => new TextRow(o.Id, !o.Customer!.Active + "r")).AsEnumerable().Select(v => (object?)v.Value), o => !o.Customer?.Active + "r"),
        ["text_not_converted"] = Select(x => x.Select(o => "r" + !o.Customer!.Checked), o => "r" + !o.Customer?.Checked),
        ["text_not_converted_member"] = Select(x => x.Select(o => new { o.Id, V = "r" + !o.Customer!.Checked }).AsEnumerable().Select(v => (object?)v.V), o => "r" + !o.Customer?.Checked),
        ["text_not_converted_record"] = Select(x => x.Select(o => new TextRow(o.Id, "r" + !o.Customer!.Checked)).AsEnumerable().Select(v => (object?)v.Value), o => "r" + !o.Customer?.Checked),
        ["text_not_twice"] = Select(x => x.Select(o => "r" + !!o.Customer!.Active), o => "r" + !!o.Customer?.Active),
        ["text_not_twice_member"] = Select(x => x.Select(o => new { o.Id, V = "r" + !!o.Customer!.Active }).AsEnumerable().Select(v => (object?)v.V), o => "r" + !!o.Customer?.Active),
        ["text_not_twice_record"] = Select(x => x.Select(o => new TextRow(o.Id, "r" + !!o.Customer!.Active)).AsEnumerable().Select(v => (object?)v.Value), o => "r" + !!o.Customer?.Active),
        ["text_two_references"] = Select(x => x.Select(o => "r" + !o.Customer!.Active + !o.Other!.Active), o => "r" + !o.Customer?.Active + !o.Other?.Active),
        ["text_two_references_member"] = Select(x => x.Select(o => new { o.Id, V = "r" + !o.Customer!.Active + !o.Other!.Active }).AsEnumerable().Select(v => (object?)v.V), o => "r" + !o.Customer?.Active + !o.Other?.Active),
        ["text_two_references_record"] = Select(x => x.Select(o => new TextRow(o.Id, "r" + !o.Customer!.Active + !o.Other!.Active)).AsEnumerable().Select(v => (object?)v.Value), o => "r" + !o.Customer?.Active + !o.Other?.Active),
        ["text_or"] = Select(x => x.Select(o => "r" + (!o.Customer!.Active || o.Total > 3)), o => "r" + (!o.Customer?.Active | o.Total > 3)),
        ["text_or_member"] = Select(x => x.Select(o => new { o.Id, V = "r" + (!o.Customer!.Active || o.Total > 3) }).AsEnumerable().Select(v => (object?)v.V), o => "r" + (!o.Customer?.Active | o.Total > 3)),
        ["text_or_record"] = Select(x => x.Select(o => new TextRow(o.Id, "r" + (!o.Customer!.Active || o.Total > 3))).AsEnumerable().Select(v => (object?)v.Value), o => "r" + (!o.Customer?.Active | o.Total > 3)),
        ["text_not_and"] = Select(x => x.Select(o => "r" + !(o.Customer!.Active && o.Total > 3)), o => "r" + !(o.Customer?.Active & o.Total > 3)),
        ["text_not_and_member"] = Select(x => x.Select(o => new { o.Id, V = "r" + !(o.Customer!.Active && o.Total > 3) }).AsEnumerable().Select(v => (object?)v.V), o => "r" + !(o.Customer?.Active & o.Total > 3)),
        ["text_not_and_record"] = Select(x => x.Select(o => new TextRow(o.Id, "r" + !(o.Customer!.Active && o.Total > 3))).AsEnumerable().Select(v => (object?)v.Value), o => "r" + !(o.Customer?.Active & o.Total > 3)),
        ["text_exclusive_or"] = Select(x => x.Select(o => "r" + (o.Customer!.Active ^ o.Flag)), o => "r" + (o.Customer?.Active ^ o.Flag)),
        ["text_exclusive_or_member"] = Select(x => x.Select(o => new { o.Id, V = "r" + (o.Customer!.Active ^ o.Flag) }).AsEnumerable().Select(v => (object?)v.V), o => "r" + (o.Customer?.Active ^ o.Flag)),
        ["text_exclusive_or_record"] = Select(x => x.Select(o => new TextRow(o.Id, "r" + (o.Customer!.Active ^ o.Flag))).AsEnumerable().Select(v => (object?)v.Value), o => "r" + (o.Customer?.Active ^ o.Flag)),
        ["text_equal"] = Select(x => x.Select(o => "r" + (!o.Customer!.Active == o.Flag)), o => "r" + (!o.Customer?.Active == o.Flag)),
        ["text_equal_member"] = Select(x => x.Select(o => new { o.Id, V = "r" + (!o.Customer!.Active == o.Flag) }).AsEnumerable().Select(v => (object?)v.V), o => "r" + (!o.Customer?.Active == o.Flag)),
        ["text_equal_record"] = Select(x => x.Select(o => new TextRow(o.Id, "r" + (!o.Customer!.Active == o.Flag))).AsEnumerable().Select(v => (object?)v.Value), o => "r" + (!o.Customer?.Active == o.Flag)),
        ["text_interpolated"] = Select(x => x.Select(o => $"r{!o.Customer!.Active}"), o => $"r{!o.Customer?.Active}"),
        ["text_interpolated_member"] = Select(x => x.Select(o => new { o.Id, V = $"r{!o.Customer!.Active}" }).AsEnumerable().Select(v => (object?)v.V), o => $"r{!o.Customer?.Active}"),
        ["text_interpolated_record"] = Select(x => x.Select(o => new TextRow(o.Id, $"r{!o.Customer!.Active}")).AsEnumerable().Select(v => (object?)v.Value), o => $"r{!o.Customer?.Active}"),
        ["text_concat"] = Select(x => x.Select(o => string.Concat("r", !o.Customer!.Active)), o => string.Concat("r", !o.Customer?.Active)),
        ["text_concat_member"] = Select(x => x.Select(o => new { o.Id, V = string.Concat("r", !o.Customer!.Active) }).AsEnumerable().Select(v => (object?)v.V), o => string.Concat("r", !o.Customer?.Active)),
        ["text_concat_record"] = Select(x => x.Select(o => new TextRow(o.Id, string.Concat("r", !o.Customer!.Active))).AsEnumerable().Select(v => (object?)v.Value), o => string.Concat("r", !o.Customer?.Active)),
        ["text_in_a_conditional"] = Select(x => x.Select(o => o.Total > 3 ? "r" + !o.Customer!.Active : "low"), o => o.Total > 3 ? "r" + !o.Customer?.Active : "low"),
        ["text_in_a_conditional_member"] = Select(x => x.Select(o => new { o.Id, V = o.Total > 3 ? "r" + !o.Customer!.Active : "low" }).AsEnumerable().Select(v => (object?)v.V), o => o.Total > 3 ? "r" + !o.Customer?.Active : "low"),
        ["text_in_a_conditional_record"] = Select(x => x.Select(o => new TextRow(o.Id, o.Total > 3 ? "r" + !o.Customer!.Active : "low")).AsEnumerable().Select(v => (object?)v.Value), o => o.Total > 3 ? "r" + !o.Customer?.Active : "low"),
        ["text_length"] = Select(x => x.Select(o => ("r" + !o.Customer!.Active).Length + ""), o => ("r" + !o.Customer?.Active).Length + ""),
        ["text_length_member"] = Select(x => x.Select(o => new { o.Id, V = ("r" + !o.Customer!.Active).Length + "" }).AsEnumerable().Select(v => (object?)v.V), o => ("r" + !o.Customer?.Active).Length + ""),
        ["text_length_record"] = Select(x => x.Select(o => new TextRow(o.Id, ("r" + !o.Customer!.Active).Length + "")).AsEnumerable().Select(v => (object?)v.Value), o => ("r" + !o.Customer?.Active).Length + ""),
        ["text_has_no_value"] = Select(x => x.Select(o => "r" + !o.Customer!.Score.HasValue), o => "r" + (o.Customer?.Score == null)),
        ["text_has_no_value_member"] = Select(x => x.Select(o => new { o.Id, V = "r" + !o.Customer!.Score.HasValue }).AsEnumerable().Select(v => (object?)v.V), o => "r" + (o.Customer?.Score == null)),
        ["text_has_no_value_record"] = Select(x => x.Select(o => new TextRow(o.Id, "r" + !o.Customer!.Score.HasValue)).AsEnumerable().Select(v => (object?)v.Value), o => "r" + (o.Customer?.Score == null)),
        ["text_not_owned"] = Select(x => x.Select(o => "r" + !o.Customer!.Home!.Open), o => "r" + (o.Customer == null ? null : o.Customer.Home?.Open != true)),
        ["text_not_owned_member"] = Select(x => x.Select(o => new { o.Id, V = "r" + !o.Customer!.Home!.Open }).AsEnumerable().Select(v => (object?)v.V), o => "r" + (o.Customer == null ? null : o.Customer.Home?.Open != true)),
        ["text_not_owned_record"] = Select(x => x.Select(o => new TextRow(o.Id, "r" + !o.Customer!.Home!.Open)).AsEnumerable().Select(v => (object?)v.Value), o => "r" + (o.Customer == null ? null : o.Customer.Home?.Open != true)),
        ["text_own"] = Select(x => x.Select(o => "r" + !o.Flag), o => "r" + !o.Flag),
        ["text_own_member"] = Select(x => x.Select(o => new { o.Id, V = "r" + !o.Flag }).AsEnumerable().Select(v => (object?)v.V), o => "r" + !o.Flag),
        ["text_own_record"] = Select(x => x.Select(o => new TextRow(o.Id, "r" + !o.Flag)).AsEnumerable().Select(v => (object?)v.Value), o => "r" + !o.Flag),
        ["text_null_checked"] = Select(x => x.Select(o => (o.Customer == null ? "none" : o.Customer.Active ? "yes" : "no").Length + ""), o => (o.Customer == null ? "none" : o.Customer.Active ? "yes" : "no").Length + ""),
        ["text_null_checked_member"] = Select(x => x.Select(o => new { o.Id, V = (o.Customer == null ? "none" : o.Customer.Active ? "yes" : "no").Length + "" }).AsEnumerable().Select(v => (object?)v.V), o => (o.Customer == null ? "none" : o.Customer.Active ? "yes" : "no").Length + ""),
        ["text_null_checked_record"] = Select(x => x.Select(o => new TextRow(o.Id, (o.Customer == null ? "none" : o.Customer.Active ? "yes" : "no").Length + "")).AsEnumerable().Select(v => (object?)v.Value), o => (o.Customer == null ? "none" : o.Customer.Active ? "yes" : "no").Length + ""),
        ["text_not_null_checked"] = Select(x => x.Select(o => (null != o.Customer ? "some" : "r").Length + "" + o.Customer!.Active), o => (o.Customer != null ? "some" : "r").Length + "" + o.Customer?.Active),
        ["text_not_null_checked_member"] = Select(x => x.Select(o => new { o.Id, V = (null != o.Customer ? "some" : "r").Length + "" + o.Customer!.Active }).AsEnumerable().Select(v => (object?)v.V), o => (o.Customer != null ? "some" : "r").Length + "" + o.Customer?.Active),
        ["text_not_null_checked_record"] = Select(x => x.Select(o => new TextRow(o.Id, (null != o.Customer ? "some" : "r").Length + "" + o.Customer!.Active)).AsEnumerable().Select(v => (object?)v.Value), o => (o.Customer != null ? "some" : "r").Length + "" + o.Customer?.Active),
        ["text_chosen"] = Select(x => x.Select(o => "r" + (o.Customer!.Active ? "a" : "b")), o => "r" + (o.Customer?.Active == true ? "a" : "b")),
        ["text_chosen_member"] = Select(x => x.Select(o => new { o.Id, V = "r" + (o.Customer!.Active ? "a" : "b") }).AsEnumerable().Select(v => (object?)v.V), o => "r" + (o.Customer?.Active == true ? "a" : "b")),
        ["text_chosen_record"] = Select(x => x.Select(o => new TextRow(o.Id, "r" + (o.Customer!.Active ? "a" : "b"))).AsEnumerable().Select(v => (object?)v.Value), o => "r" + (o.Customer?.Active == true ? "a" : "b")),
        ["text_not_chosen"] = Select(x => x.Select(o => "r" + (!o.Customer!.Active ? "a" : "b")), o => "r" + (!o.Customer?.Active == true ? "a" : "b")),
        ["text_not_chosen_member"] = Select(x => x.Select(o => new { o.Id, V = "r" + (!o.Customer!.Active ? "a" : "b") }).AsEnumerable().Select(v => (object?)v.V), o => "r" + (!o.Customer?.Active == true ? "a" : "b")),
        ["text_not_chosen_record"] = Select(x => x.Select(o => new TextRow(o.Id, "r" + (!o.Customer!.Active ? "a" : "b"))).AsEnumerable().Select(v => (object?)v.Value), o => "r" + (!o.Customer?.Active == true ? "a" : "b")),
        ["text_derived_guarded_record"] = (
            db => from o in db.Orders join v in db.Set<Vip>() on o.CustomerId equals v.Id into vips from v in vips.DefaultIfEmpty() orderby o.Id select (object?)new TextRow(o.Id, "r" + (v != null ? v.Active : false)),
            x => x.Select(o => (object?)new TextRow(o.Id, "r" + (o.Customer is Vip ? o.Customer.Active : false)))),
        ["text_derived_not_record"] = (
            db => from o in db.Orders join v in db.Set<Vip>() on o.CustomerId equals v.Id into vips from v in vips.DefaultIfEmpty() orderby o.Id select (object?)new TextRow(o.Id, "r" + !v.Active),
            x => x.Select(o => (object?)new TextRow(o.Id, "r" + !(o.Customer as Vip)?.Active))),
        ["text_derived_not_length_record"] = (
            db => from o in db.Orders join v in db.Set<Vip>() on o.CustomerId equals v.Id into vips from v in vips.DefaultIfEmpty() orderby o.Id select (object?)new TextRow(o.Id, ("r" + !v.Active).Length + ""),
            x => x.Select(o => (object?)new TextRow(o.Id, ("r" + !(o.Customer as Vip)?.Active).Length + ""))),
        ["text_derived_not_member"] = (
            db => from o in db.Orders join v in db.Set<Vip>() on o.CustomerId equals v.Id into vips from v in vips.DefaultIfEmpty() orderby o.Id select (object?)new { o.Id, V = "r" + !v.Active },
            x => x.Select(o => (object?)new { o.Id, V = "r" + !(o.Customer as Vip)?.Active })),
        ["text_beside_the_entity"] = Select(x => x.Select(o => new { o, V = "r" + !o.Customer!.Active }).AsEnumerable().Select(v => (object?)v.V), o => "r" + !o.Customer?.Active),
        ["text_rows"] = Rows(r => r.Select(i => "r" + !i.Product!.Active), _ => true, i => "r" + !i.Product?.Active),
        ["text_rows_record"] = Rows(r => r.Select(i => new TextRow(0, "r" + !i.Product!.Active)).AsEnumerable().Select(v => (object?)v.Value), _ => true, i => "r" + !i.Product?.Active),

        // HasValue is false without the customer, never null (#561).
        ["has_no_value"] = Where(x => x.Where(o => !o.Customer!.Score.HasValue), o => o.Customer?.Score == null),
        ["has_no_value_owned"] = Where(x => x.Where(o => !o.Customer!.Home!.Rooms.HasValue), o => o.Customer?.Home?.Rooms == null),
        ["has_no_value_date"] = Where(x => x.Where(o => !o.Customer!.Since.HasValue), o => o.Customer?.Since == null),
        ["has_no_value_bool"] = Where(x => x.Where(o => !o.Customer!.Agreed.HasValue), o => o.Customer?.Agreed == null),
        ["has_no_value_downcast"] = Where(x => x.Where(o => !((Vip)o.Customer!).Points.HasValue), o => (o.Customer as Vip)?.Points == null),
        ["has_value"] = Where(x => x.Where(o => o.Customer!.Score.HasValue), o => o.Customer?.Score != null),
        ["has_value_not_twice"] = Where(x => x.Where(o => !!o.Customer!.Score.HasValue), o => o.Customer?.Score != null),
        ["has_value_equal_false"] = Where(x => x.Where(o => o.Customer!.Score.HasValue == false), o => o.Customer?.Score == null),
        ["has_value_not_equal_true"] = Where(x => x.Where(o => o.Customer!.Score.HasValue != true), o => o.Customer?.Score == null),
        ["has_value_equal_flag"] = Where(x => x.Where(o => o.Customer!.Score.HasValue == o.Flag), o => o.Customer?.Score != null == o.Flag),
        ["has_no_value_equal_flag"] = Where(x => x.Where(o => !o.Customer!.Score.HasValue == o.Flag), o => o.Customer?.Score == null == o.Flag),
        ["has_value_equal_references"] = Where(x => x.Where(o => o.Customer!.Score.HasValue == o.Other!.Score.HasValue), o => o.Customer?.Score != null == (o.Other?.Score != null)),
        ["has_value_exclusive_or"] = Where(x => x.Where(o => o.Customer!.Score.HasValue ^ o.Flag), o => o.Customer?.Score != null ^ o.Flag),
        ["has_no_value_and"] = Where(x => x.Where(o => !o.Customer!.Score.HasValue && o.Total > 3), o => o.Customer?.Score == null && o.Total > 3),
        ["has_value_not_or"] = Where(x => x.Where(o => !(o.Customer!.Score.HasValue || o.Flag)), o => !(o.Customer?.Score != null || o.Flag)),
        ["has_no_value_or_not_active"] = Where(x => x.Where(o => !(o.Customer!.Score.HasValue && o.Customer.Active)), o => !(o.Customer?.Score != null && o.Customer.Active)),
        ["has_no_value_or_not"] = Where(x => x.Where(o => !o.Customer!.Score.HasValue || !o.Customer.Active), o => o.Customer?.Score == null || !o.Customer.Active),
        ["has_no_value_conditional"] = Where(x => x.Where(o => o.Total > 3 ? !o.Customer!.Score.HasValue : o.Flag), o => o.Total > 3 ? o.Customer?.Score == null : o.Flag),
        ["has_no_value_member_of_conditional"] = Where(x => x.Where(o => !(o.Customer != null ? o.Customer : o.Other)!.Score.HasValue), o => (o.Customer ?? o.Other)?.Score == null),
        ["has_no_value_EF_Property"] = Where(x => x.Where(o => !EF.Property<int?>(o.Customer!, "Score").HasValue), o => o.Customer?.Score == null),
        ["has_value_equal_active"] = Where(x => x.Where(o => o.Customer!.Score.HasValue == o.Customer.Active), o => o.Customer?.Score != null == o.Customer?.Active),
        ["has_no_value_equal_active"] = Where(x => x.Where(o => !o.Customer!.Score.HasValue == o.Customer.Active), o => o.Customer?.Score == null == o.Customer?.Active),
        ["has_value_not_equal_active"] = Where(x => x.Where(o => o.Customer!.Score.HasValue != o.Customer.Active), o => o.Customer?.Score != null != o.Customer?.Active),
        ["has_no_value_not_equal_active"] = Where(x => x.Where(o => !o.Customer!.Score.HasValue != o.Customer.Active), o => o.Customer?.Score == null != o.Customer?.Active),
        ["has_value_exclusive_or_active"] = Where(x => x.Where(o => o.Customer!.Score.HasValue ^ o.Customer.Active), o => (o.Customer?.Score != null ^ o.Customer?.Active) == true),
        ["has_value_select_and_active"] = Select(x => x.Select(o => new { V = o.Customer!.Score.HasValue && o.Customer.Active }).AsEnumerable().Select(v => (object?)v.V), o => o.Customer?.Score != null && o.Customer.Active),
        ["has_no_value_after_select"] = (
            db => db.Orders.OrderBy(o => o.Id).Select(o => new { o.Id, o.Customer!.Score }).Where(x => !x.Score.HasValue).AsEnumerable().Select(x => (object?)x.Id),
            x => x.Where(o => o.Customer?.Score == null).Select(o => (object?)o.Id)),
        ["has_no_value_count"] = (db => [db.Orders.Count(o => !o.Customer!.Score.HasValue)], x => [x.Count(o => o.Customer?.Score == null)]),
        ["has_no_value_all"] = (db => [db.Orders.Where(o => o.Customer == null).All(o => !o.Customer!.Score.HasValue)], _ => [true]),
        ["has_no_value_select"] = Select(x => x.Select(o => (object?)!o.Customer!.Score.HasValue), o => o.Customer?.Score == null),
        ["has_no_value_select_member"] = Select(x => x.Select(o => new { V = !o.Customer!.Score.HasValue }).AsEnumerable().Select(v => (object?)v.V), o => o.Customer?.Score == null),
        ["has_no_value_select_nullable"] = Select(x => x.Select(o => (object?)(bool?)!o.Customer!.Score.HasValue), o => o.Customer?.Score == null),
        ["has_no_value_select_or"] = Select(x => x.Select(o => new { V = !o.Customer!.Score.HasValue || o.Total > 3 }).AsEnumerable().Select(v => (object?)v.V), o => o.Customer?.Score == null || o.Total > 3),
        ["has_no_value_select_conditional"] = Select(x => x.Select(o => !o.Customer!.Score.HasValue ? "none" : "some"), o => o.Customer?.Score == null ? "none" : "some"),
        ["has_no_value_order_by"] = (
            db => db.Orders.OrderBy(o => !o.Customer!.Score.HasValue).ThenBy(o => o.Id).Select(o => (object?)o.Id),
            x => x.OrderBy(o => o.Customer?.Score == null).ThenBy(o => o.Id).Select(o => (object?)o.Id)),
        ["has_no_value_distinct"] = (
            db => db.Orders.Select(o => o.Customer).Distinct().Where(c => !c!.Score.HasValue).OrderBy(c => c!.Id).AsEnumerable().Select(c => (object?)c?.Id),
            x => x.Select(o => o.Customer).Distinct().Where(c => c?.Score == null).OrderBy(c => c?.Id).Select(c => (object?)c?.Id)),
        ["has_no_value_rows"] = Rows(r => r.Where(i => !i.Product!.Score.HasValue).Select(i => (object?)i.Name), i => i.Product?.Score == null, i => i.Name),
        ["has_no_value_rows_count"] = (db => [JoinedRows(db).Count(i => !i.Product!.Score.HasValue)], x => [JoinedRows(x).Count(i => i.Product?.Score == null)]),

        // Rows that are the referenced entity itself
        ["distinct_where"] = (
            db => db.Orders.Select(o => o.Customer).Distinct().Where(c => !c!.Active).OrderBy(c => c!.Id).AsEnumerable().Select(c => (object?)c?.Id),
            x => x.Select(o => o.Customer).Distinct().Where(c => !c?.Active == true).OrderBy(c => c?.Id).Select(c => (object?)c?.Id)),
        ["distinct_order_by"] = (
            db => db.Orders.Select(o => o.Customer).Distinct().OrderBy(c => !c!.Active).ThenBy(c => c!.Id).AsEnumerable().Select(c => (object?)c?.Id),
            x => x.Select(o => o.Customer).Distinct().OrderBy(c => !c?.Active).ThenBy(c => c?.Id).Select(c => (object?)c?.Id)),
        ["distinct_all"] = (
            db => [db.Orders.Select(o => o.Customer).Distinct().Where(c => c == null || !c.Active).All(c => !c!.Active)],
            _ => [false]),

        // The rows of a SelectMany, joined to the reference
        ["rows_where"] = Rows(r => r.Where(i => !i.Product!.Active).Select(i => (object?)i.Name), i => !i.Product?.Active == true, i => i.Name),
        ["rows_conditional"] = Rows(r => r.Select(i => !i.Product!.Active ? "no" : "other"), _ => true, i => !i.Product?.Active == true ? "no" : "other"),
        ["rows_nullable"] = Rows(r => r.Select(i => (object?)(bool?)!i.Product!.Active), _ => true, i => !i.Product?.Active),
        ["rows_count"] = (db => [JoinedRows(db).Count(i => !i.Product!.Active)], x => [JoinedRows(x).Count(i => !i.Product?.Active == true)]),
        ["rows_all"] = (db => [JoinedRows(db).Where(i => i.Product == null).All(i => !i.Product!.Active)], _ => [false]),
        ["rows_order_by"] = (
            db => JoinedRows(db).OrderBy(i => !i.Product!.Active).ThenBy(i => i.Name).Select(i => (object?)i.Name),
            x => JoinedRows(x).OrderBy(i => !i.Product?.Active).ThenBy(i => i.Name, StringComparer.Ordinal).Select(i => (object?)i.Name)),
    };

    public static TheoryData<string, MongoQueryProvider> Cases
    {
        get
        {
            var cases = new TheoryData<string, MongoQueryProvider>();
            foreach (var shape in Shapes.Keys)
            {
                cases.Add(shape, MongoQueryProvider.NativeOnly);
                cases.Add(shape, MongoQueryProvider.Native);
            }

            return cases;
        }
    }

    [Theory, MemberData(nameof(Cases))]
    public void Matches_the_query_over_objects(string shape, MongoQueryProvider mode)
    {
        using var db = Setup(mode);
        var (query, expected) = Shapes[shape];
        Assert.Equal(expected(Objects()), query(db).ToList());
    }

    [Fact]
    public void A_condition_that_is_null_throws_when_read_as_a_bool()
    {
        foreach (var mode in new[] { MongoQueryProvider.NativeOnly, MongoQueryProvider.Native })
        {
            using var db = Setup(mode);
            Throws(() => db.Orders.Select(o => !o.Customer!.Active || o.Total > 3).ToList());
            Throws(() => db.Orders.Select(o => new { V = !o.Customer!.Active || o.Total > 3 }).ToList());
            Throws(() => db.Orders.Select(o => new { o.Id, W = new { V = !(o.Customer!.Active && o.Total > 3) } }).ToList());
        }

        static void Throws(Func<object> query)
            => Assert.IsNotType<NativeTranslationNotSupportedException>(Assert.Throws<InvalidOperationException>(query));
    }

    private static (Func<Db, IEnumerable<object?>>, Func<List<Order>, IEnumerable<object?>>) Where(
        Func<IQueryable<Order>, IQueryable<Order>> query, Func<Order, bool> expected)
        => (db => query(db.Orders).OrderBy(o => o.Id).Select(o => (object?)o.Id), x => x.Where(expected).Select(o => (object?)o.Id));

    private static (Func<Db, IEnumerable<object?>>, Func<List<Order>, IEnumerable<object?>>) Select(
        Func<IQueryable<Order>, IEnumerable<object?>> query, Func<Order, object?> expected)
        => (db => query(db.Orders.OrderBy(o => o.Id)), x => x.Select(expected));

    private static (Func<Db, IEnumerable<object?>>, Func<List<Order>, IEnumerable<object?>>) Rows(
        Func<IQueryable<ItemRow>, IEnumerable<object?>> query, Func<ItemRow, bool> where, Func<ItemRow, object?> expected)
        => (db => query(JoinedRows(db).OrderBy(i => i.Name)), x => JoinedRows(x).Where(where).OrderBy(i => i.Name, StringComparer.Ordinal).Select(expected));

    private static IQueryable<ItemRow> JoinedRows(Db db)
        => from o in db.Orders
           from i in o.Items
           join p in db.Customers on i.ProductId equals p.Id into products
           from p in products.DefaultIfEmpty()
           select new ItemRow { Name = i.Name, Product = p };

    private static IEnumerable<ItemRow> JoinedRows(List<Order> orders)
        => orders.SelectMany(o => o.Items.Select(i => new ItemRow { Name = i.Name, Product = i.ProductId == null ? null : o.Customer }));

    private static readonly Lock SeedLock = new();
    private static readonly HashSet<string> Seeded = [];

    private Db Setup(MongoQueryProvider mode)
    {
        lock (SeedLock)
        {
            if (Seeded.Add(database.MongoDatabase.DatabaseNamespace.DatabaseName))
            {
                using var seed = new Db(database, MongoQueryProvider.NativeOnly);
                seed.AddRange(Objects());
                seed.SaveChanges();
            }
        }

        return new Db(database, mode);
    }

    private static List<Order> Objects()
    {
        var active = new Customer { Id = 1, Active = true, Checked = true, Score = 3, Since = new(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc), Agreed = false, Home = new() { Open = true, Rooms = 2 } };
        var inactive = new Customer { Id = 2, Home = new() };
        var gold = new Vip { Id = 3, Gold = true, Checked = true, Score = 0, Points = 5 };
        var vip = new Vip { Id = 4, Active = true };
        return
        [
            Create(1, active, inactive, 1, true), Create(2, inactive, null, 5, false), Create(3, gold, active, 5, true), Create(4, vip, gold, 1, false),
            Create(5, null, null, 5, true), Create(6, null, active, 5, false), Create(7, null, inactive, 1, true), Create(8, null, null, 1, false)
        ];

        static Order Create(int id, Customer? customer, Customer? other, int total, bool flag)
            => new()
            {
                Id = id,
                Customer = customer,
                CustomerId = customer?.Id,
                Other = other,
                OtherId = other?.Id,
                Total = total,
                Flag = flag,
                Items = [new() { Name = $"{id}a", ProductId = customer?.Id }, new() { Name = $"{id}b" }]
            };
    }

    public record TextRow(int Id, string Value);

    public class ItemRow
    {
        public string Name { get; set; } = "";
        public Customer? Product { get; set; }
    }

    public class Home
    {
        public bool Open { get; set; }
        public int? Rooms { get; set; }
    }

    public class Item
    {
        public string Name { get; set; } = "";
        public int? ProductId { get; set; }
    }

    public class Customer
    {
        public int Id { get; set; }
        public bool Active { get; set; }
        public bool Checked { get; set; }
        public int? Score { get; set; }
        public DateTime? Since { get; set; }
        public bool? Agreed { get; set; }
        public Home? Home { get; set; }
    }

    public class Vip : Customer
    {
        public bool Gold { get; set; }
        public int? Points { get; set; }
    }

    public class Order
    {
        public int Id { get; set; }
        public int Total { get; set; }
        public bool Flag { get; set; }
        public int? CustomerId { get; set; }
        public Customer? Customer { get; set; }
        public int? OtherId { get; set; }
        public Customer? Other { get; set; }
        public List<Item> Items { get; set; } = [];
    }

    public class Db(TemporaryDatabaseFixture fixture, MongoQueryProvider mode) : DbContext
    {
        public DbSet<Order> Orders { get; set; } = null!;
        public DbSet<Customer> Customers { get; set; } = null!;

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
            => optionsBuilder
                .UseMongoDB(fixture.Client, fixture.MongoDatabase.DatabaseNamespace.DatabaseName, o => o.UseQueryProvider(mode))
                .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Order>(b =>
            {
                b.Property(o => o.Id).ValueGeneratedNever();
                b.HasOne(o => o.Customer).WithMany().HasForeignKey(o => o.CustomerId);
                b.HasOne(o => o.Other).WithMany().HasForeignKey(o => o.OtherId);
                b.OwnsMany(o => o.Items);
            });
            modelBuilder.Entity<Customer>(b =>
            {
                b.Property(c => c.Id).ValueGeneratedNever();
                b.Property(c => c.Checked).HasConversion(v => v ? "Y" : "N", v => v == "Y");
                b.OwnsOne(c => c.Home);
            });
            modelBuilder.Entity<Vip>();
        }
    }
}
