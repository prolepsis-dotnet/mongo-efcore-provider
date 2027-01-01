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
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.TestUtilities;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;

namespace MongoDB.EntityFrameworkCore.SpecificationTests.Query;

public class PrimitiveCollectionsQueryMongoTest : PrimitiveCollectionsQueryTestBase<PrimitiveCollectionsQueryMongoTest.PrimitiveCollectionsQueryMongoFixture>
{
    public PrimitiveCollectionsQueryMongoTest(PrimitiveCollectionsQueryMongoFixture fixture)
        : base(fixture)
        => Fixture.TestMqlLoggerFactory.Clear();

    [ConditionalFact]
    public virtual void Check_all_tests_overridden()
        => TestHelpers.AssertAllMethodsOverridden(GetType());

#if EF11
    // Fails: new in the EF11 upstream package; asserts any failure until triaged. EF-X605
    public override Task Inline_collection_in_query_filter()
        => base.Inline_collection_in_query_filter();

    // Fails: Query shape (navigation/projection/set operation) not translated EF-X526
    public override Task Inline_collection_SelectMany_with_unreferenced_collection_value()
        => SpecFails.TranslationFailedAsync(() => base.Inline_collection_SelectMany_with_unreferenced_collection_value());

    public override Task Parameter_collection_FrozenSet_of_ints_Contains_int()
        => base.Parameter_collection_FrozenSet_of_ints_Contains_int();

    public override Task Parameter_collection_IReadOnlySet_of_ints_Contains_int()
        => base.Parameter_collection_IReadOnlySet_of_ints_Contains_int();

    public override Task Parameter_collection_ReadOnlyCollectionWithContains_of_ints_Contains_int()
        => base.Parameter_collection_ReadOnlyCollectionWithContains_of_ints_Contains_int();

    public override Task Parameter_collection_Count_with_huge_number_of_values_over_2_operations_same_parameter_different_property()
        => base.Parameter_collection_Count_with_huge_number_of_values_over_2_operations_same_parameter_different_property();

    public override Task Parameter_collection_of_ints_Contains_int_with_huge_number_of_values_over_2_operations_same_parameter_different_property()
        => base.Parameter_collection_of_ints_Contains_int_with_huge_number_of_values_over_2_operations_same_parameter_different_property();

    public override Task Static_readonly_collection_List_of_ints_Contains_int()
        => base.Static_readonly_collection_List_of_ints_Contains_int();

    public override Task Static_readonly_collection_FrozenSet_of_ints_Contains_int()
        => base.Static_readonly_collection_FrozenSet_of_ints_Contains_int();

    public override Task Static_readonly_collection_ImmutableArray_of_ints_Contains_int()
        => base.Static_readonly_collection_ImmutableArray_of_ints_Contains_int();

    public override Task Column_collection_of_strings_Contains()
        => base.Column_collection_of_strings_Contains();

    public override Task Column_collection_of_strings_Contains_null()
        => base.Column_collection_of_strings_Contains_null();

    // Fails: refused as the upstream test expects, but it asks for exactly InvalidOperationException and the provider throws a type derived from it; the exception type of an unsupported query is not contract EF-X705
    public override Task Column_with_custom_converter()
        => SpecFails.ThrowsAsync<global::Xunit.Sdk.ThrowsException>(() => base.Column_with_custom_converter(), "NativeTranslationNotSupportedException");

    public override Task Parameter_with_inferred_value_converter()
        => base.Parameter_with_inferred_value_converter();

    // Fails: Count over an inline list of converted values compared with a converted property is not translated #283
    public override Task Constant_with_inferred_value_converter()
        => SpecFails.TranslationFailedAsync(() => base.Constant_with_inferred_value_converter());

    public override Task Multidimensional_array_is_not_supported()
        => base.Multidimensional_array_is_not_supported();

    public override Task Min_on_MemoryExtensions()
        => base.Min_on_MemoryExtensions();

    public override Task Max_on_MemoryExtensions()
        => base.Max_on_MemoryExtensions();

    public override Task Compiled_query_with_uncorrelated_parameter_collection_expression()
        => base.Compiled_query_with_uncorrelated_parameter_collection_expression();

    public override Task Project_collection_from_entity_type_with_owned()
        => base.Project_collection_from_entity_type_with_owned();

    public override Task Subquery_over_primitive_collection_on_inheritance_derived_type()
        => base.Subquery_over_primitive_collection_on_inheritance_derived_type();
#endif

    public override async Task Inline_collection_of_ints_Contains()
    {
        await base.Inline_collection_of_ints_Contains();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "Int" : { "$in" : [10, 999] } } }
""");
    }

    public override async Task Inline_collection_of_nullable_ints_Contains()
    {
        await base.Inline_collection_of_nullable_ints_Contains();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "NullableInt" : { "$in" : [10, 999] } } }
""");
    }

    public override async Task Inline_collection_of_nullable_ints_Contains_null()
    {
        await base.Inline_collection_of_nullable_ints_Contains_null();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "NullableInt" : { "$in" : [null, 999] } } }
""");
    }

    public override async Task Inline_collection_Count_with_zero_values()
    {
        await base.Inline_collection_Count_with_zero_values();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$size" : { "$filter" : { "input" : [], "as" : "e", "cond" : { "$and" : [{ "$gt" : [{ "$ifNull" : ["$_id", null] }, null] }, { "$gt" : ["$$e", { "$ifNull" : ["$_id", null] }] }] } } } }, 1] } } }
""");
    }

    public override async Task Inline_collection_Count_with_one_value()
    {
        await base.Inline_collection_Count_with_one_value();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$size" : { "$filter" : { "input" : [2], "as" : "e", "cond" : { "$and" : [{ "$gt" : [{ "$ifNull" : ["$_id", null] }, null] }, { "$gt" : ["$$e", { "$ifNull" : ["$_id", null] }] }] } } } }, 1] } } }
""");
    }

    public override async Task Inline_collection_Count_with_two_values()
    {
        await base.Inline_collection_Count_with_two_values();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$size" : { "$filter" : { "input" : [2, 999], "as" : "e", "cond" : { "$and" : [{ "$gt" : [{ "$ifNull" : ["$_id", null] }, null] }, { "$gt" : ["$$e", { "$ifNull" : ["$_id", null] }] }] } } } }, 1] } } }
""");
    }

    public override async Task Inline_collection_Count_with_three_values()
    {
        await base.Inline_collection_Count_with_three_values();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$size" : { "$filter" : { "input" : [2, 999, 1000], "as" : "e", "cond" : { "$and" : [{ "$gt" : [{ "$ifNull" : ["$_id", null] }, null] }, { "$gt" : ["$$e", { "$ifNull" : ["$_id", null] }] }] } } } }, 2] } } }
""");
    }

    public override async Task Inline_collection_Contains_with_zero_values()
    {
        await base.Inline_collection_Contains_with_zero_values();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "_id" : { "$in" : [] } } }
""");
    }

    public override async Task Inline_collection_Contains_with_one_value()
    {
        await base.Inline_collection_Contains_with_one_value();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "_id" : { "$in" : [2] } } }
""");
    }

    public override async Task Inline_collection_Contains_with_two_values()
    {
        await base.Inline_collection_Contains_with_two_values();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "_id" : { "$in" : [2, 999] } } }
""");
    }

    public override async Task Inline_collection_Contains_with_three_values()
    {
        await base.Inline_collection_Contains_with_three_values();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "_id" : { "$in" : [2, 999, 1000] } } }
""");
    }

    public override async Task Inline_collection_Contains_with_all_parameters()
    {
        await base.Inline_collection_Contains_with_all_parameters();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "_id" : { "$in" : [2, 999] } } }
""");
    }

    public override async Task Inline_collection_Contains_with_constant_and_parameter()
    {
        await base.Inline_collection_Contains_with_constant_and_parameter();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "_id" : { "$in" : [2, 999] } } }
""");
    }

    public override async Task Inline_collection_Contains_with_mixed_value_types()
    {
        await base.Inline_collection_Contains_with_mixed_value_types();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$in" : [{ "$ifNull" : ["$Int", null] }, [999, { "$literal" : 11 }, { "$ifNull" : ["$_id", null] }, { "$add" : ["$_id", "$Int"] }]] } } }
""");
    }

    public override async Task Inline_collection_List_Contains_with_mixed_value_types()
    {
        await base.Inline_collection_List_Contains_with_mixed_value_types();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$in" : [{ "$ifNull" : ["$Int", null] }, [999, { "$literal" : 11 }, { "$ifNull" : ["$_id", null] }, { "$add" : ["$_id", "$Int"] }]] } } }
""");
    }

    public override async Task Inline_collection_Contains_as_Any_with_predicate()
    {
        await base.Inline_collection_Contains_as_Any_with_predicate();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "_id" : { "$in" : [2, 999] } } }
""");
    }

    public override async Task Inline_collection_negated_Contains_as_All()
    {
        await base.Inline_collection_negated_Contains_as_All();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "_id" : { "$nin" : [2, 999] } } }
""");
    }

    public override async Task Inline_collection_Min_with_two_values()
    {
        await base.Inline_collection_Min_with_two_values();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$min" : [[30, { "$ifNull" : ["$Int", null] }]] }, 30] } } }
""");
    }

    public override async Task Inline_collection_List_Min_with_two_values()
    {
        await base.Inline_collection_List_Min_with_two_values();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$min" : [[30, { "$ifNull" : ["$Int", null] }]] }, 30] } } }
""");
    }

    public override async Task Inline_collection_Max_with_two_values()
    {
        await base.Inline_collection_Max_with_two_values();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$max" : [[30, { "$ifNull" : ["$Int", null] }]] }, 30] } } }
""");
    }

    public override async Task Inline_collection_List_Max_with_two_values()
    {
        await base.Inline_collection_List_Max_with_two_values();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$max" : [[30, { "$ifNull" : ["$Int", null] }]] }, 30] } } }
""");
    }

    public override async Task Inline_collection_Min_with_three_values()
    {
        await base.Inline_collection_Min_with_three_values();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$min" : [[30, { "$ifNull" : ["$Int", null] }, { "$literal" : 25 }]] }, 25] } } }
""");
    }

    public override async Task Inline_collection_List_Min_with_three_values()
    {
        await base.Inline_collection_List_Min_with_three_values();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$min" : [[30, { "$ifNull" : ["$Int", null] }, { "$literal" : 25 }]] }, 25] } } }
""");
    }

    public override async Task Inline_collection_Max_with_three_values()
    {
        await base.Inline_collection_Max_with_three_values();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$max" : [[30, { "$ifNull" : ["$Int", null] }, { "$literal" : 35 }]] }, 35] } } }
""");
    }

    public override async Task Inline_collection_List_Max_with_three_values()
    {
        await base.Inline_collection_List_Max_with_three_values();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$max" : [[30, { "$ifNull" : ["$Int", null] }, { "$literal" : 35 }]] }, 35] } } }
""");
    }

    public override async Task Inline_collection_of_nullable_value_type_Min()
    {
        await base.Inline_collection_of_nullable_value_type_Min();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$min" : [[30, { "$ifNull" : ["$Int", null] }, { "$literal" : 25 }]] }, 25] } } }
""");
    }

    public override async Task Inline_collection_of_nullable_value_type_Max()
    {
        await base.Inline_collection_of_nullable_value_type_Max();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$max" : [[30, { "$ifNull" : ["$Int", null] }, { "$literal" : 35 }]] }, 35] } } }
""");
    }

    public override async Task Inline_collection_of_nullable_value_type_with_null_Min()
    {
        await base.Inline_collection_of_nullable_value_type_with_null_Min();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$min" : [[30, { "$ifNull" : ["$NullableInt", null] }, { "$literal" : null }]] }, 30] } } }
""");
    }

    public override async Task Inline_collection_of_nullable_value_type_with_null_Max()
    {
        await base.Inline_collection_of_nullable_value_type_with_null_Max();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$max" : [[30, { "$ifNull" : ["$NullableInt", null] }, { "$literal" : null }]] }, 30] } } }
""");
    }

    public override async Task Inline_collection_with_single_parameter_element_Contains()
    {
        await base.Inline_collection_with_single_parameter_element_Contains();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "_id" : { "$in" : [2] } } }
""");
    }

    public override async Task Inline_collection_with_single_parameter_element_Count()
    {
        await base.Inline_collection_with_single_parameter_element_Count();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$size" : { "$filter" : { "input" : [{ "$literal" : 2 }], "as" : "e", "cond" : { "$and" : [{ "$gt" : [{ "$ifNull" : ["$_id", null] }, null] }, { "$gt" : ["$$e", { "$ifNull" : ["$_id", null] }] }] } } } }, 1] } } }
""");
    }

    public override async Task Inline_collection_Contains_with_EF_Parameter()
    {
        await base.Inline_collection_Contains_with_EF_Parameter();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "_id" : { "$in" : [2, 999, 1000] } } }
""");
    }

    public override async Task Inline_collection_Contains_with_IEnumerable_EF_Parameter()
    {
        await base.Inline_collection_Contains_with_IEnumerable_EF_Parameter();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "NullableString" : { "$in" : ["10", "a", "aa"] } } }
""");
    }

    public override async Task Inline_collection_Count_with_column_predicate_with_EF_Parameter()
    {
        await base.Inline_collection_Count_with_column_predicate_with_EF_Parameter();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$size" : { "$filter" : { "input" : { "$literal" : [2, 999, 1000] }, "as" : "e", "cond" : { "$and" : [{ "$gt" : [{ "$ifNull" : ["$_id", null] }, null] }, { "$gt" : ["$$e", { "$ifNull" : ["$_id", null] }] }] } } } }, 2] } } }
""");
    }

    public override async Task Parameter_collection_Count()
    {
        await base.Parameter_collection_Count();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$size" : { "$filter" : { "input" : { "$literal" : [2, 999] }, "as" : "e", "cond" : { "$and" : [{ "$gt" : [{ "$ifNull" : ["$_id", null] }, null] }, { "$gt" : ["$$e", { "$ifNull" : ["$_id", null] }] }] } } } }, 1] } } }
""");
    }

    public override async Task Parameter_collection_of_ints_Contains_int()
    {
        await base.Parameter_collection_of_ints_Contains_int();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "Int" : { "$in" : [10, 999] } } }
""",
            //
            """
PrimitiveCollectionsEntity.{ "$match" : { "Int" : { "$nin" : [10, 999] } } }
""");
    }

#if EF10
    public override async Task Parameter_collection_IReadOnlySet_of_ints_Contains_int()
    {
        await base.Parameter_collection_IReadOnlySet_of_ints_Contains_int();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "Int" : { "$in" : [10, 999] } } }
""",
            //
            """
PrimitiveCollectionsEntity.{ "$match" : { "Int" : { "$nin" : [10, 999] } } }
""");
    }
#endif

#if EF10
    public override async Task Parameter_collection_ReadOnlyCollectionWithContains_of_ints_Contains_int()
    {
        await base.Parameter_collection_ReadOnlyCollectionWithContains_of_ints_Contains_int();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "Int" : { "$in" : [10, 999] } } }
""",
            //
            """
PrimitiveCollectionsEntity.{ "$match" : { "Int" : { "$nin" : [10, 999] } } }
""");
    }
#endif

    public override async Task Parameter_collection_HashSet_of_ints_Contains_int()
    {
        await base.Parameter_collection_HashSet_of_ints_Contains_int();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "Int" : { "$in" : [10, 999] } } }
""",
            //
            """
PrimitiveCollectionsEntity.{ "$match" : { "Int" : { "$nin" : [10, 999] } } }
""");
    }

    public override async Task Parameter_collection_ImmutableArray_of_ints_Contains_int()
    {
        await base.Parameter_collection_ImmutableArray_of_ints_Contains_int();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "Int" : { "$in" : [10, 999] } } }
""",
            //
            """
PrimitiveCollectionsEntity.{ "$match" : { "Int" : { "$nin" : [10, 999] } } }
""");
    }

    public override async Task Parameter_collection_of_ints_Contains_nullable_int()
    {
        await base.Parameter_collection_of_ints_Contains_nullable_int();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "NullableInt" : { "$in" : [10, 999] } } }
""",
            //
            """
PrimitiveCollectionsEntity.{ "$match" : { "NullableInt" : { "$nin" : [10, 999] } } }
""");
    }

    public override async Task Parameter_collection_of_nullable_ints_Contains_int()
    {
        await base.Parameter_collection_of_nullable_ints_Contains_int();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "Int" : { "$in" : [10, 999] } } }
""",
            //
            """
PrimitiveCollectionsEntity.{ "$match" : { "Int" : { "$nin" : [10, 999] } } }
""");
    }

    public override async Task Parameter_collection_of_nullable_ints_Contains_nullable_int()
    {
        await base.Parameter_collection_of_nullable_ints_Contains_nullable_int();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "NullableInt" : { "$in" : [null, 999] } } }
""",
            //
            """
PrimitiveCollectionsEntity.{ "$match" : { "NullableInt" : { "$nin" : [null, 999] } } }
""");
    }

    public override async Task Parameter_collection_of_nullable_ints_Contains_nullable_int_with_EF_Parameter()
    {
        await base.Parameter_collection_of_nullable_ints_Contains_nullable_int_with_EF_Parameter();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "NullableInt" : { "$in" : [null, 999] } } }
""");
    }

    public override async Task Parameter_collection_of_structs_Contains_struct()
    {
        await base.Parameter_collection_of_structs_Contains_struct();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "WrappedId" : { "$in" : [22, 33] } } }
""",
            //
            """
PrimitiveCollectionsEntity.{ "$match" : { "WrappedId" : { "$nin" : [11, 44] } } }
""");
    }

    public override async Task Parameter_collection_of_structs_Contains_nullable_struct()
    {
        await base.Parameter_collection_of_structs_Contains_nullable_struct();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "NullableWrappedId" : { "$in" : [22, 33] } } }
""",
            //
            """
PrimitiveCollectionsEntity.{ "$match" : { "NullableWrappedId" : { "$nin" : [11, 44] } } }
""");
    }

    public override async Task Parameter_collection_of_structs_Contains_nullable_struct_with_nullable_comparer()
    {
        // Fails: Contains over collection of structs with value converter not translated or serializer mismatch EF-X504
        await SpecFails.ThrowsAsync(() => base.Parameter_collection_of_structs_Contains_nullable_struct_with_nullable_comparer(), "WrappedId");
    }

    public override async Task Parameter_collection_of_nullable_structs_Contains_struct()
    {
        await base.Parameter_collection_of_nullable_structs_Contains_struct();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "WrappedId" : { "$in" : [null, 22] } } }
""",
            //
            """
PrimitiveCollectionsEntity.{ "$match" : { "WrappedId" : { "$nin" : [11, 44] } } }
""");
    }

    public override async Task Parameter_collection_of_nullable_structs_Contains_nullable_struct()
    {
        await base.Parameter_collection_of_nullable_structs_Contains_nullable_struct();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "NullableWrappedId" : { "$in" : [null, 22] } } }
""",
            //
            """
PrimitiveCollectionsEntity.{ "$match" : { "NullableWrappedId" : { "$nin" : [11, 44] } } }
""");
    }

    public override async Task Parameter_collection_of_nullable_structs_Contains_nullable_struct_with_nullable_comparer()
    {
        // Fails: Contains over collection of structs with value converter not translated or serializer mismatch EF-X504
        await SpecFails.ThrowsAsync(() => base.Parameter_collection_of_nullable_structs_Contains_nullable_struct_with_nullable_comparer(), "WrappedId");
    }

    public override async Task Parameter_collection_of_strings_Contains_string()
    {
        await base.Parameter_collection_of_strings_Contains_string();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "String" : { "$in" : ["10", "999"] } } }
""",
            //
            """
PrimitiveCollectionsEntity.{ "$match" : { "String" : { "$nin" : ["10", "999"] } } }
""");
    }

    public override async Task Parameter_collection_of_strings_Contains_nullable_string()
    {
        await base.Parameter_collection_of_strings_Contains_nullable_string();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "NullableString" : { "$in" : ["10", "999"] } } }
""",
            //
            """
PrimitiveCollectionsEntity.{ "$match" : { "NullableString" : { "$nin" : ["10", "999"] } } }
""");
    }

    public override async Task Parameter_collection_of_nullable_strings_Contains_string()
    {
        await base.Parameter_collection_of_nullable_strings_Contains_string();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "String" : { "$in" : ["10", null] } } }
""",
            //
            """
PrimitiveCollectionsEntity.{ "$match" : { "String" : { "$nin" : ["10", null] } } }
""");
    }

    public override async Task Parameter_collection_of_nullable_strings_Contains_nullable_string()
    {
        await base.Parameter_collection_of_nullable_strings_Contains_nullable_string();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "NullableString" : { "$in" : ["999", null] } } }
""",
            //
            """
PrimitiveCollectionsEntity.{ "$match" : { "NullableString" : { "$nin" : ["999", null] } } }
""");
    }

    public override async Task Parameter_collection_of_DateTimes_Contains()
    {
        await base.Parameter_collection_of_DateTimes_Contains();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "DateTime" : { "$in" : [{ "$date" : "2020-01-10T12:30:00Z" }, { "$date" : "9999-01-01T00:00:00Z" }] } } }
""");
    }

    public override async Task Parameter_collection_of_bools_Contains()
    {
        await base.Parameter_collection_of_bools_Contains();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "Bool" : { "$in" : [true] } } }
""");
    }

    public override async Task Parameter_collection_of_enums_Contains()
    {
        await base.Parameter_collection_of_enums_Contains();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "Enum" : { "$in" : [0, 3] } } }
""");
    }

    public override async Task Parameter_collection_null_Contains()
    {
        await base.Parameter_collection_null_Contains();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "Int" : { "$in" : [] } } }
""");
    }

    public override async Task Parameter_collection_empty_Contains()
    {
        await base.Parameter_collection_empty_Contains();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "Int" : { "$in" : [] } } }
""");
    }

    public override async Task Parameter_collection_empty_Join()
    {
        // Fails: Join over primitive collection not translated EF-X017
        await SpecFails.ThrowsAsync(() => base.Parameter_collection_empty_Join(), "Join");
    }

    public override async Task Parameter_collection_Contains_with_EF_Constant()
    {
        await base.Parameter_collection_Contains_with_EF_Constant();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "_id" : { "$in" : [2, 999, 1000] } } }
""");
    }

    public override async Task Parameter_collection_Where_with_EF_Constant_Where_Any()
    {
        await base.Parameter_collection_Where_with_EF_Constant_Where_Any();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$gte" : [{ "$size" : { "$filter" : { "input" : { "$literal" : [2, 999, 1000] }, "as" : "e", "cond" : { "$gt" : ["$$e", 0] } } } }, 1] } } }
""");
    }

    public override async Task Parameter_collection_Count_with_column_predicate_with_EF_Constant()
    {
        await base.Parameter_collection_Count_with_column_predicate_with_EF_Constant();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$size" : { "$filter" : { "input" : { "$literal" : [2, 999, 1000] }, "as" : "e", "cond" : { "$and" : [{ "$gt" : [{ "$ifNull" : ["$_id", null] }, null] }, { "$gt" : ["$$e", { "$ifNull" : ["$_id", null] }] }] } } } }, 2] } } }
""");
    }

    public override async Task Parameter_collection_Count_with_huge_number_of_values()
    {
        await base.Parameter_collection_Count_with_huge_number_of_values();

        AssertMql();
    }

    public override async Task Parameter_collection_Count_with_huge_number_of_values_over_5_operations()
    {
        await base.Parameter_collection_Count_with_huge_number_of_values_over_5_operations();

        AssertMql();
    }

    public override async Task Parameter_collection_Count_with_huge_number_of_values_over_5_operations_same_parameter()
    {
        await base.Parameter_collection_Count_with_huge_number_of_values_over_5_operations_same_parameter();

        AssertMql();
    }

#if !EF11
    public override async Task Parameter_collection_Count_with_huge_number_of_values_over_2_operations_same_parameter_different_type_mapping()
    {
        await base.Parameter_collection_Count_with_huge_number_of_values_over_2_operations_same_parameter_different_type_mapping();

        AssertMql();
    }
#endif

    public override async Task Parameter_collection_Count_with_huge_number_of_values_over_5_operations_forced_constants()
    {
        await base.Parameter_collection_Count_with_huge_number_of_values_over_5_operations_forced_constants();

        AssertMql();
    }

    public override async Task Parameter_collection_Count_with_huge_number_of_values_over_5_operations_mixed_parameters_constants()
    {
        await base.Parameter_collection_Count_with_huge_number_of_values_over_5_operations_mixed_parameters_constants();

        AssertMql();
    }

    public override async Task Parameter_collection_of_ints_Contains_int_with_huge_number_of_values()
    {
        await base.Parameter_collection_of_ints_Contains_int_with_huge_number_of_values();

        AssertMql();
    }

    public override async Task Parameter_collection_of_ints_Contains_int_with_huge_number_of_values_over_5_operations()
    {
        await base.Parameter_collection_of_ints_Contains_int_with_huge_number_of_values_over_5_operations();

        AssertMql();
    }

    public override async Task Parameter_collection_of_ints_Contains_int_with_huge_number_of_values_over_5_operations_same_parameter()
    {
        await base.Parameter_collection_of_ints_Contains_int_with_huge_number_of_values_over_5_operations_same_parameter();

        AssertMql();
    }

#if !EF11
    public override async Task Parameter_collection_of_ints_Contains_int_with_huge_number_of_values_over_2_operations_same_parameter_different_type_mapping()
    {
        await base.Parameter_collection_of_ints_Contains_int_with_huge_number_of_values_over_2_operations_same_parameter_different_type_mapping();

        AssertMql();
    }
#endif

    public override async Task Parameter_collection_of_ints_Contains_int_with_huge_number_of_values_over_5_operations_forced_constants()
    {
        await base.Parameter_collection_of_ints_Contains_int_with_huge_number_of_values_over_5_operations_forced_constants();

        AssertMql();
    }

    public override async Task Parameter_collection_of_ints_Contains_int_with_huge_number_of_values_over_5_operations_mixed_parameters_constants()
    {
        await base.Parameter_collection_of_ints_Contains_int_with_huge_number_of_values_over_5_operations_mixed_parameters_constants();

        AssertMql();
    }

    public override async Task Column_collection_of_ints_Contains()
    {
        await base.Column_collection_of_ints_Contains();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "Ints" : { "$eq" : 10 } } }
""");
    }

    public override async Task Column_collection_of_nullable_ints_Contains()
    {
        await base.Column_collection_of_nullable_ints_Contains();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "NullableInts" : { "$eq" : 10 } } }
""");
    }

    public override async Task Column_collection_of_nullable_ints_Contains_null()
    {
        await base.Column_collection_of_nullable_ints_Contains_null();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "NullableInts" : { "$elemMatch" : { "$eq" : null } } } }
""");
    }

#if !EF11
    public override async Task Column_collection_of_strings_contains_null()
    {
        await base.Column_collection_of_strings_contains_null();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "Strings" : { "$elemMatch" : { "$eq" : null } } } }
""");
    }
#endif

    public override async Task Column_collection_of_nullable_strings_contains_null()
    {
        await base.Column_collection_of_nullable_strings_contains_null();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "NullableStrings" : { "$elemMatch" : { "$eq" : null } } } }
""");
    }

    public override async Task Column_collection_of_bools_Contains()
    {
        await base.Column_collection_of_bools_Contains();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "Bools" : { "$eq" : true } } }
""");
    }

    public override async Task Contains_on_Enumerable()
    {
        await base.Contains_on_Enumerable();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "Int" : { "$in" : [10, 999] } } }
""");
    }

    public override async Task Contains_on_MemoryExtensions()
    {
        await base.Contains_on_MemoryExtensions();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "Int" : { "$in" : [10, 999] } } }
""");
    }

    public override async Task Contains_with_MemoryExtensions_with_null_comparer()
    {
        await base.Contains_with_MemoryExtensions_with_null_comparer();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "Int" : { "$in" : [10, 999] } } }
""");
    }

    public override async Task Column_collection_Count_method()
    {
        await base.Column_collection_Count_method();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "Ints.1" : { "$exists" : true }, "Ints.2" : { "$exists" : false } } }
""");
    }

    public override async Task Column_collection_Length()
    {
        await base.Column_collection_Length();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "Ints.1" : { "$exists" : true }, "Ints.2" : { "$exists" : false } } }
""");
    }

    public override async Task Column_collection_Count_with_predicate()
    {
        await base.Column_collection_Count_with_predicate();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$size" : { "$filter" : { "input" : { "$ifNull" : ["$Ints", []] }, "as" : "e", "cond" : { "$gt" : ["$$e", 1] } } } }, 2] } } }
""");
    }

    public override async Task Column_collection_Where_Count()
    {
        await base.Column_collection_Where_Count();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$size" : { "$filter" : { "input" : { "$ifNull" : ["$Ints", []] }, "as" : "e", "cond" : { "$gt" : ["$$e", 1] } } } }, 2] } } }
""");
    }

    public override async Task Column_collection_index_int()
    {
        await base.Column_collection_index_int();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "Ints.1" : { "$eq" : 10 } } }
""");
    }

    public override async Task Column_collection_index_string()
    {
        await base.Column_collection_index_string();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "Strings.1" : { "$eq" : "10" } } }
""");
    }

    public override async Task Column_collection_index_datetime()
    {
        await base.Column_collection_index_datetime();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "DateTimes.1" : { "$eq" : { "$date" : "2020-01-10T12:30:00Z" } } } }
""");
    }

    public override async Task Column_collection_index_beyond_end()
    {
        await base.Column_collection_index_beyond_end();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "Ints.999" : { "$eq" : 10 } } }
""");
    }

    public override async Task Nullable_reference_column_collection_index_equals_nullable_column()
    {
        await base.Nullable_reference_column_collection_index_equals_nullable_column();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$ifNull" : [{ "$ifNull" : [{ "$arrayElemAt" : ["$NullableStrings", 2] }, null] }, null] }, { "$ifNull" : ["$NullableString", null] }] } } }
""");
    }

    public override async Task Non_nullable_reference_column_collection_index_equals_nullable_column()
    {
        await base.Non_nullable_reference_column_collection_index_equals_nullable_column();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$and" : [{ "Strings.0" : { "$exists" : true } }, { "$expr" : { "$eq" : [{ "$ifNull" : [{ "$ifNull" : [{ "$arrayElemAt" : ["$Strings", 1] }, null] }, null] }, { "$ifNull" : ["$NullableString", null] }] } }] } }
""");
    }

    public override async Task Inline_collection_index_Column()
    {
        await base.Inline_collection_index_Column();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$ifNull" : [{ "$cond" : { "if" : { "$gte" : ["$Int", 0] }, "then" : { "$arrayElemAt" : [[1, 2, 3], "$Int"] }, "else" : null } }, null] }, 1] } } }
""");
    }

    public override async Task Inline_collection_index_Column_with_EF_Constant()
    {
        await base.Inline_collection_index_Column_with_EF_Constant();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$ifNull" : [{ "$cond" : { "if" : { "$gte" : ["$Int", 0] }, "then" : { "$arrayElemAt" : [{ "$literal" : [1, 2, 3] }, "$Int"] }, "else" : null } }, null] }, 1] } } }
""");
    }

    public override async Task Inline_collection_value_index_Column()
    {
        await base.Inline_collection_value_index_Column();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$ifNull" : [{ "$cond" : { "if" : { "$gte" : ["$Int", 0] }, "then" : { "$arrayElemAt" : [[1, { "$ifNull" : ["$Int", null] }, 3], "$Int"] }, "else" : null } }, null] }, 1] } } }
""");
    }

    public override async Task Inline_collection_List_value_index_Column()
    {
        await base.Inline_collection_List_value_index_Column();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$ifNull" : [{ "$cond" : { "if" : { "$gte" : ["$Int", 0] }, "then" : { "$arrayElemAt" : [[1, { "$ifNull" : ["$Int", null] }, 3], "$Int"] }, "else" : null } }, null] }, 1] } } }
""");
    }

    public override async Task Parameter_collection_index_Column_equal_Column()
    {
        await base.Parameter_collection_index_Column_equal_Column();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$ifNull" : [{ "$ifNull" : [{ "$cond" : { "if" : { "$gte" : ["$Int", 0] }, "then" : { "$arrayElemAt" : [{ "$literal" : [0, 2, 3] }, "$Int"] }, "else" : null } }, null] }, null] }, { "$ifNull" : ["$Int", null] }] } } }
""");
    }

    public override async Task Parameter_collection_index_Column_equal_constant()
    {
        await base.Parameter_collection_index_Column_equal_constant();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$ifNull" : [{ "$cond" : { "if" : { "$gte" : ["$Int", 0] }, "then" : { "$arrayElemAt" : [{ "$literal" : [1, 2, 3] }, "$Int"] }, "else" : null } }, null] }, 1] } } }
""");
    }

    public override async Task Column_collection_ElementAt()
    {
        await base.Column_collection_ElementAt();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "Ints.1" : { "$eq" : 10 } } }
""");
    }

    public override async Task Column_collection_First()
    {
        await base.Column_collection_First();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "Ints.0" : { "$eq" : 1 } } }
""");
    }

    public override async Task Column_collection_FirstOrDefault()
    {
        await base.Column_collection_FirstOrDefault();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$ifNull" : [{ "$arrayElemAt" : ["$Ints", 0] }, { "$literal" : 0 }] }, 1] } } }
""");
    }

    public override async Task Column_collection_Single()
    {
        // Fails: Single/SingleOrDefault over a primitive collection not translated EF-X502
        await SpecFails.TranslationFailedAsync(() => base.Column_collection_Single());
    }

    public override async Task Column_collection_SingleOrDefault()
    {
        // Fails: Single/SingleOrDefault over a primitive collection not translated EF-X502
        await SpecFails.TranslationFailedAsync(() => base.Column_collection_SingleOrDefault());
    }

    public override async Task Column_collection_Skip()
    {
        await base.Column_collection_Skip();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$size" : { "$slice" : [{ "$ifNull" : ["$Ints", []] }, 1, 2147483647] } }, 2] } } }
""");
    }

    public override async Task Column_collection_Take()
    {
        await base.Column_collection_Take();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$in" : [{ "$literal" : 11 }, { "$slice" : [{ "$ifNull" : ["$Ints", []] }, 2] }] } } }
""");
    }

    public override async Task Column_collection_Skip_Take()
    {
        await base.Column_collection_Skip_Take();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$in" : [{ "$literal" : 11 }, { "$slice" : [{ "$slice" : [{ "$ifNull" : ["$Ints", []] }, 1, 2147483647] }, 2] }] } } }
""");
    }

    public override async Task Column_collection_Where_Skip()
    {
        await base.Column_collection_Where_Skip();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$size" : { "$slice" : [{ "$filter" : { "input" : { "$ifNull" : ["$Ints", []] }, "as" : "e", "cond" : { "$gt" : ["$$e", 1] } } }, 1, 2147483647] } }, 3] } } }
""");
    }

    public override async Task Column_collection_Where_Take()
    {
        await base.Column_collection_Where_Take();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$size" : { "$slice" : [{ "$filter" : { "input" : { "$ifNull" : ["$Ints", []] }, "as" : "e", "cond" : { "$gt" : ["$$e", 1] } } }, 2] } }, 2] } } }
""");
    }

    public override async Task Column_collection_Where_Skip_Take()
    {
        await base.Column_collection_Where_Skip_Take();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$size" : { "$slice" : [{ "$slice" : [{ "$filter" : { "input" : { "$ifNull" : ["$Ints", []] }, "as" : "e", "cond" : { "$gt" : ["$$e", 1] } } }, 1, 2147483647] }, 2] } }, 1] } } }
""");
    }

    public override async Task Column_collection_Contains_over_subquery()
    {
        await base.Column_collection_Contains_over_subquery();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$in" : [{ "$literal" : 11 }, { "$filter" : { "input" : { "$ifNull" : ["$Ints", []] }, "as" : "e", "cond" : { "$gt" : ["$$e", 1] } } }] } } }
""");
    }

    public override async Task Column_collection_OrderByDescending_ElementAt()
    {
        if (!TestServer.SupportsSortArray)
        {
            return;
        }

        await base.Column_collection_OrderByDescending_ElementAt();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$ifNull" : [{ "$arrayElemAt" : [{ "$sortArray" : { "input" : { "$ifNull" : ["$Ints", []] }, "sortBy" : -1 } }, 0] }, null] }, 111] } } }
""");
    }

    public override async Task Column_collection_Where_ElementAt()
    {
        await base.Column_collection_Where_ElementAt();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$ifNull" : [{ "$arrayElemAt" : [{ "$filter" : { "input" : { "$ifNull" : ["$Ints", []] }, "as" : "e", "cond" : { "$gt" : ["$$e", 1] } } }, 0] }, null] }, 11] } } }
""");
    }

    public override async Task Column_collection_Any()
    {
        await base.Column_collection_Any();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "Ints.0" : { "$exists" : true } } }
""");
    }

    public override async Task Column_collection_Distinct()
    {
        await base.Column_collection_Distinct();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$size" : { "$setUnion" : [{ "$ifNull" : ["$Ints", []] }] } }, 3] } } }
""");
    }

    public override async Task Column_collection_SelectMany()
    {
        // Fails: Primitive-collection projection/SelectMany/Union/Concat/ordering not translated EF-X500
        await SpecFails.ThrowsAsync(() => base.Column_collection_SelectMany(), "could not be translated");
    }

    public override async Task Column_collection_SelectMany_with_filter()
    {
        // Fails: Primitive-collection projection/SelectMany/Union/Concat/ordering not translated EF-X500
        await SpecFails.ThrowsAsync(() => base.Column_collection_SelectMany_with_filter(), "could not be translated");
    }

    public override async Task Column_collection_SelectMany_with_Select_to_anonymous_type()
    {
        // Fails: Primitive-collection projection/SelectMany/Union/Concat/ordering not translated EF-X500
        await SpecFails.ThrowsAsync(() => base.Column_collection_SelectMany_with_Select_to_anonymous_type(), "could not be translated");
    }

    public override async Task Column_collection_projection_from_top_level()
    {
        await base.Column_collection_projection_from_top_level();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$sort" : { "_id" : 1 } }, { "$project" : { "Ints" : "$Ints", "_id" : 0 } }
""");
    }

    public override async Task Column_collection_Join_parameter_collection()
    {
        // Fails: Join over primitive collection not translated EF-X017
        await SpecFails.ThrowsAsync(() => base.Column_collection_Join_parameter_collection(), "Join");
    }

    public override async Task Inline_collection_Join_ordered_column_collection()
    {
        // Fails: Join over primitive collection not translated EF-X017
        await SpecFails.ThrowsAsync(() => base.Inline_collection_Join_ordered_column_collection(), "Join");
    }

    public override async Task Parameter_collection_Concat_column_collection()
    {
        await base.Parameter_collection_Concat_column_collection();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$size" : { "$concatArrays" : [{ "$literal" : [11, 111] }, { "$ifNull" : ["$Ints", []] }] } }, 2] } } }
""");
    }

    public override async Task Parameter_collection_with_type_inference_for_JsonScalarExpression()
    {
        await base.Parameter_collection_with_type_inference_for_JsonScalarExpression();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$project" : { "_v" : { "$cond" : { "if" : { "$ne" : ["$_id", 0] }, "then" : { "$ifNull" : [{ "$cond" : { "if" : { "$gte" : [{ "$mod" : ["$Int", 2] }, 0] }, "then" : { "$arrayElemAt" : [{ "$literal" : ["one", "two"] }, { "$mod" : ["$Int", 2] }] }, "else" : null } }, null] }, "else" : { "$literal" : "foo" } } }, "_id" : 0 } }
""");
    }

    public override async Task Column_collection_Union_parameter_collection()
    {
        await base.Column_collection_Union_parameter_collection();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$size" : { "$setUnion" : [{ "$ifNull" : ["$Ints", []] }, { "$literal" : [11, 111] }] } }, 2] } } }
""");
    }

    public override async Task Column_collection_Intersect_inline_collection()
    {
        await base.Column_collection_Intersect_inline_collection();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$size" : { "$setIntersection" : [{ "$ifNull" : ["$Ints", []] }, [11, 111]] } }, 2] } } }
""");
    }

    public override async Task Inline_collection_Except_column_collection()
    {
        await base.Inline_collection_Except_column_collection();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$size" : { "$filter" : { "input" : { "$setDifference" : [[11, 111], { "$ifNull" : ["$Ints", []] }] }, "as" : "e", "cond" : { "$eq" : [{ "$mod" : ["$$e", 2] }, 1] } } } }, 2] } } }
""");
    }

    public override async Task Column_collection_Where_Union()
    {
        await base.Column_collection_Where_Union();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$size" : { "$setUnion" : [{ "$filter" : { "input" : { "$ifNull" : ["$Ints", []] }, "as" : "e", "cond" : { "$gt" : ["$$e", 100] } } }, [50]] } }, 2] } } }
""");
    }

    public override async Task Column_collection_equality_parameter_collection()
    {
        await base.Column_collection_equality_parameter_collection();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "Ints" : { "$eq" : [1, 10] } } }
""");
    }

    public override async Task Column_collection_Concat_parameter_collection_equality_inline_collection()
    {
        await base.Column_collection_Concat_parameter_collection_equality_inline_collection();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$concatArrays" : [{ "$ifNull" : ["$Ints", []] }, { "$literal" : [1, 10] }] }, [1, 11, 111, 1, 10]] } } }
""");
    }

    public override async Task Column_collection_equality_inline_collection()
    {
        await base.Column_collection_equality_inline_collection();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "Ints" : { "$eq" : [1, 10] } } }
""");
    }

    public override async Task Column_collection_equality_inline_collection_with_parameters()
    {
        await base.Column_collection_equality_inline_collection_with_parameters();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "Ints" : { "$eq" : [1, 10] } } }
""");
    }

    public override async Task Column_collection_Where_equality_inline_collection()
    {
        await base.Column_collection_Where_equality_inline_collection();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$filter" : { "input" : { "$ifNull" : ["$Ints", []] }, "as" : "e", "cond" : { "$ne" : ["$$e", 11] } } }, [1, 111]] } } }
""");
    }

    public override async Task Parameter_collection_in_subquery_Count_as_compiled_query()
    {
        await base.Parameter_collection_in_subquery_Count_as_compiled_query();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$size" : { "$filter" : { "input" : { "$literal" : [111] }, "as" : "e", "cond" : { "$and" : [{ "$gt" : [{ "$ifNull" : ["$_id", null] }, null] }, { "$gt" : ["$$e", { "$ifNull" : ["$_id", null] }] }] } } } }, 1] } } }, { "$count" : "v" }
""");
    }

    public override async Task Parameter_collection_in_subquery_Union_column_collection_as_compiled_query()
    {
        await base.Parameter_collection_in_subquery_Union_column_collection_as_compiled_query();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$size" : { "$setUnion" : [{ "$literal" : [111] }, { "$ifNull" : ["$Ints", []] }] } }, 3] } } }
""");
    }

    public override async Task Parameter_collection_in_subquery_Union_column_collection()
    {
        await base.Parameter_collection_in_subquery_Union_column_collection();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$size" : { "$setUnion" : [{ "$literal" : [111] }, { "$ifNull" : ["$Ints", []] }] } }, 3] } } }
""");
    }

    public override async Task Parameter_collection_in_subquery_Union_column_collection_nested()
    {
        if (!TestServer.SupportsSortArray)
        {
            return;
        }

        await base.Parameter_collection_in_subquery_Union_column_collection_nested();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$size" : { "$setUnion" : [{ "$literal" : [111] }, { "$slice" : [{ "$sortArray" : { "input" : { "$setUnion" : [{ "$slice" : [{ "$sortArray" : { "input" : { "$ifNull" : ["$Ints", []] }, "sortBy" : 1 } }, 1, 2147483647] }] }, "sortBy" : -1 } }, 20] }] } }, 3] } } }
""");
    }

    public override void Parameter_collection_in_subquery_and_Convert_as_compiled_query()
    {
        base.Parameter_collection_in_subquery_and_Convert_as_compiled_query();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "String" : { "$eq" : "foo" } } }
""");
    }

    public override async Task Parameter_collection_in_subquery_Union_another_parameter_collection_as_compiled_query()
    {
        await base.Parameter_collection_in_subquery_Union_another_parameter_collection_as_compiled_query();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : true } }
""");
    }

    public override async Task Column_collection_in_subquery_Union_parameter_collection()
    {
        await base.Column_collection_in_subquery_Union_parameter_collection();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$eq" : [{ "$size" : { "$setUnion" : [{ "$slice" : [{ "$ifNull" : ["$Ints", []] }, 1, 2147483647] }, { "$literal" : [10, 111] }] } }, 3] } } }
""");
    }

    public override async Task Project_collection_of_ints_simple()
    {
        await base.Project_collection_of_ints_simple();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$sort" : { "_id" : 1 } }, { "$project" : { "Ints" : "$Ints", "_id" : 0 } }
""");
    }

    public override async Task Project_collection_of_ints_ordered()
    {
        if (!TestServer.SupportsSortArray)
        {
            return;
        }

        await base.Project_collection_of_ints_ordered();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$sort" : { "_id" : 1 } }, { "$project" : { "_v" : { "$sortArray" : { "input" : { "$ifNull" : ["$Ints", []] }, "sortBy" : -1 } }, "_id" : 0 } }
""");
    }

    public override async Task Project_collection_of_datetimes_filtered()
    {
        await base.Project_collection_of_datetimes_filtered();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$sort" : { "_id" : 1 } }, { "$project" : { "_v" : { "$filter" : { "input" : { "$ifNull" : ["$DateTimes", []] }, "as" : "e", "cond" : { "$ne" : [{ "$dayOfMonth" : "$$e" }, 1] } } }, "_id" : 0 } }
""");
    }

    public override async Task Project_collection_of_nullable_ints_with_paging()
    {
        await base.Project_collection_of_nullable_ints_with_paging();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$sort" : { "_id" : 1 } }, { "$project" : { "_v" : { "$slice" : [{ "$ifNull" : ["$NullableInts", []] }, 20] }, "_id" : 0 } }
""");
    }

    public override async Task Project_collection_of_nullable_ints_with_paging2()
    {
        if (!TestServer.SupportsSortArray)
        {
            return;
        }

        await base.Project_collection_of_nullable_ints_with_paging2();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$sort" : { "_id" : 1 } }, { "$project" : { "_v" : { "$slice" : [{ "$sortArray" : { "input" : { "$ifNull" : ["$NullableInts", []] }, "sortBy" : 1 } }, 1, 2147483647] }, "_id" : 0 } }
""");
    }

    public override async Task Project_collection_of_nullable_ints_with_paging3()
    {
        await base.Project_collection_of_nullable_ints_with_paging3();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$sort" : { "_id" : 1 } }, { "$project" : { "_v" : { "$slice" : [{ "$ifNull" : ["$NullableInts", []] }, 2, 2147483647] }, "_id" : 0 } }
""");
    }

    public override async Task Project_collection_of_ints_with_distinct()
    {
        await base.Project_collection_of_ints_with_distinct();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$sort" : { "_id" : 1 } }, { "$project" : { "_v" : { "$setUnion" : [{ "$ifNull" : ["$Ints", []] }] }, "_id" : 0 } }
""");
    }

    public override async Task Project_collection_of_nullable_ints_with_distinct()
    {
        await base.Project_collection_of_nullable_ints_with_distinct();

        AssertMql();
    }

    public override async Task Project_collection_of_ints_with_ToList_and_FirstOrDefault()
    {
        await base.Project_collection_of_ints_with_ToList_and_FirstOrDefault();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$sort" : { "_id" : 1 } }, { "$limit" : 1 }, { "$project" : { "_v" : { "$ifNull" : ["$Ints", []] }, "_id" : 0 } }
""");
    }

    public override async Task Project_empty_collection_of_nullables_and_collection_only_containing_nulls()
    {
        await base.Project_empty_collection_of_nullables_and_collection_only_containing_nulls();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$sort" : { "_id" : 1 } }, { "$project" : { "Empty" : { "$filter" : { "input" : { "$ifNull" : ["$NullableInts", []] }, "as" : "e", "cond" : false } }, "OnlyNull" : { "$filter" : { "input" : { "$ifNull" : ["$NullableInts", []] }, "as" : "e", "cond" : { "$eq" : ["$$e", null] } } }, "_id" : 0 } }
""");
    }

    public override async Task Project_multiple_collections()
    {
        if (!TestServer.SupportsSortArray)
        {
            return;
        }

        await base.Project_multiple_collections();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$sort" : { "_id" : 1 } }, { "$project" : { "Ints" : { "$ifNull" : ["$Ints", []] }, "OrderedInts" : { "$sortArray" : { "input" : { "$ifNull" : ["$Ints", []] }, "sortBy" : -1 } }, "FilteredDateTimes" : { "$filter" : { "input" : { "$ifNull" : ["$DateTimes", []] }, "as" : "e", "cond" : { "$ne" : [{ "$dayOfMonth" : "$$e" }, 1] } } }, "FilteredDateTimes2" : { "$filter" : { "input" : { "$ifNull" : ["$DateTimes", []] }, "as" : "e", "cond" : { "$gt" : ["$$e", { "$date" : "2000-01-01T00:00:00Z" }] } } }, "_id" : 0 } }
""");
    }

    public override async Task Project_primitive_collections_element()
    {
        await base.Project_primitive_collections_element();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "_id" : { "$lt" : 4 } } }, { "$sort" : { "_id" : 1 } }, { "$project" : { "Indexer" : { "$ifNull" : [{ "$arrayElemAt" : ["$Ints", 0] }, null] }, "EnumerableElementAt" : { "$ifNull" : [{ "$arrayElemAt" : ["$DateTimes", 0] }, null] }, "QueryableElementAt" : { "$ifNull" : [{ "$arrayElemAt" : ["$Strings", 1] }, null] }, "_id" : 0 } }
""");
    }

    public override async Task Project_inline_collection()
    {
        await base.Project_inline_collection();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$project" : { "_ctorArg0" : "$String", "_ctorArg1" : { "$literal" : "foo" }, "_id" : 0 } }
""");
    }

    public override async Task Project_inline_collection_with_Union()
    {
        // Fails: Primitive-collection projection/SelectMany/Union/Concat/ordering not translated EF-X500
        await SpecFails.ThrowsAsync(() => base.Project_inline_collection_with_Union(), "could not be translated");
    }

    public override async Task Project_inline_collection_with_Concat()
    {
        // Fails: Primitive-collection projection/SelectMany/Union/Concat/ordering not translated EF-X500
        await SpecFails.ThrowsAsync(() => base.Project_inline_collection_with_Concat(), "could not be translated");
    }

    public override async Task Nested_contains_with_Lists_and_no_inferred_type_mapping()
    {
        await base.Nested_contains_with_Lists_and_no_inferred_type_mapping();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$in" : [{ "$cond" : { "if" : { "$in" : [{ "$ifNull" : ["$Int", null] }, { "$literal" : [1, 2, 3] }] }, "then" : { "$literal" : "one" }, "else" : { "$literal" : "two" } } }, { "$literal" : ["one", "two", "three"] }] } } }
""");
    }

    public override async Task Nested_contains_with_arrays_and_no_inferred_type_mapping()
    {
        await base.Nested_contains_with_arrays_and_no_inferred_type_mapping();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$in" : [{ "$cond" : { "if" : { "$in" : [{ "$ifNull" : ["$Int", null] }, { "$literal" : [1, 2, 3] }] }, "then" : { "$literal" : "one" }, "else" : { "$literal" : "two" } } }, { "$literal" : ["one", "two", "three"] }] } } }
""");
    }

    public override async Task Values_of_enum_casted_to_underlying_value()
    {
        await base.Values_of_enum_casted_to_underlying_value();

        AssertMql(
            """
PrimitiveCollectionsEntity.{ "$match" : { "$expr" : { "$gt" : [{ "$size" : { "$filter" : { "input" : [0, 1, 2, 3], "as" : "e", "cond" : { "$eq" : ["$$e", { "$ifNull" : ["$Int", null] }] } } } }, 0] } } }
""");
    }





































































































































    private void AssertMql(params string[] expected)
        => Fixture.TestMqlLoggerFactory.AssertBaseline(expected);

    private TestServer TestServer
        => ((MongoTestStore)Fixture.TestStore).TestServer;

    public class PrimitiveCollectionsQueryMongoFixture : PrimitiveCollectionsQueryFixtureBase
    {
        private ITestStoreFactory? _testStoreFactory;

        protected override ITestStoreFactory TestStoreFactory
            => _testStoreFactory!;

        // Short, because EF11's base class appends to it for the tests with their own model, and MongoDB allows 63 characters.
        protected override string StoreName { get; } = TestDatabaseNamer.GetUniqueDatabaseName("PrimColl");

        public TestMqlLoggerFactory TestMqlLoggerFactory
            => (TestMqlLoggerFactory)ListLoggerFactory;

        protected override void OnModelCreating(ModelBuilder modelBuilder, DbContext context)
        {
            base.OnModelCreating(modelBuilder, context);

            // Blocker: the provider cannot serialize a ValueConverter over a nullable value type
            // ("Unsupported ValueConverter for 'Nullable<WrappedId>'"), which fails seeding for every test.
            modelBuilder.Entity<PrimitiveCollectionsEntity>().Ignore(e => e.NullableWrappedIdWithNullableComparer);
        }

        public override DbContextOptionsBuilder AddOptions(DbContextOptionsBuilder builder)
            => base.AddOptions(builder)
                .ConfigureWarnings(w => w.Ignore(CoreEventId.MappedPropertyIgnoredWarning));

        public override async LifetimeTask InitializeAsync()
        {
            var server = await TestServer.GetOrInitializeTestServerAsync(MongoCondition.None);
            _testStoreFactory = new MongoTestStoreFactory(server);

            await base.InitializeAsync();
        }
    }
}
