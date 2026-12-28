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

#if !EF8 && !EF9

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.Translations;
using Microsoft.EntityFrameworkCore.TestUtilities;
using Microsoft.EntityFrameworkCore.Query.Translations.Temporal;
namespace MongoDB.EntityFrameworkCore.SpecificationTests.Query.Translations;

public class DateOnlyTranslationsMongoTest : DateOnlyTranslationsTestBase<MongoBasicTypesQueryFixture>
{
    public DateOnlyTranslationsMongoTest(MongoBasicTypesQueryFixture fixture)
        : base(fixture)
        => Fixture.TestMqlLoggerFactory.Clear();

    [ConditionalFact]
    public virtual void Check_all_tests_overridden()
        => TestHelpers.AssertAllMethodsOverridden(GetType());

    // <generated>
    // Fails: DateOnly/TimeOnly/TimeSpan/DateTimeOffset members and methods are not translated EF-X321
    public override Task AddDays()
        => SpecFails.TranslationFailedAsync(() => base.AddDays());

    // Fails: DateOnly/TimeOnly/TimeSpan/DateTimeOffset members and methods are not translated EF-X321
    public override Task AddMonths()
        => SpecFails.TranslationFailedAsync(() => base.AddMonths());

    // Fails: DateOnly/TimeOnly/TimeSpan/DateTimeOffset members and methods are not translated EF-X321
    public override Task AddYears()
        => SpecFails.TranslationFailedAsync(() => base.AddYears());

    // Fails: DateOnly/TimeOnly/TimeSpan/DateTimeOffset members and methods are not translated EF-X321
    public override Task Day()
        => SpecFails.TranslationFailedAsync(() => base.Day());

    // Fails: DateOnly/TimeOnly/TimeSpan/DateTimeOffset members and methods are not translated EF-X321
    public override Task DayNumber()
        => SpecFails.TranslationFailedAsync(() => base.DayNumber());

    // Fails: DateOnly/TimeOnly/TimeSpan/DateTimeOffset members and methods are not translated EF-X321
    public override Task DayNumber_subtraction()
        => SpecFails.TranslationFailedAsync(() => base.DayNumber_subtraction());

    // Fails: DateOnly/TimeOnly/TimeSpan/DateTimeOffset members and methods are not translated EF-X321
    public override Task DayOfWeek()
        => SpecFails.TranslationFailedAsync(() => base.DayOfWeek());

    // Fails: DateOnly/TimeOnly/TimeSpan/DateTimeOffset members and methods are not translated EF-X321
    public override Task DayOfYear()
        => SpecFails.TranslationFailedAsync(() => base.DayOfYear());

    // Fails: DateOnly/TimeOnly/TimeSpan/DateTimeOffset members and methods are not translated EF-X321
    public override Task FromDateTime()
        => SpecFails.TranslationFailedAsync(() => base.FromDateTime());

    // Fails: DateOnly/TimeOnly/TimeSpan/DateTimeOffset members and methods are not translated EF-X321
    public override Task FromDateTime_compared_to_constant_and_parameter()
        => SpecFails.TranslationFailedAsync(() => base.FromDateTime_compared_to_constant_and_parameter());

    // Fails: DateOnly/TimeOnly/TimeSpan/DateTimeOffset members and methods are not translated EF-X321
    public override Task FromDateTime_compared_to_property()
        => SpecFails.TranslationFailedAsync(() => base.FromDateTime_compared_to_property());

    // Fails: DateOnly/TimeOnly/TimeSpan/DateTimeOffset members and methods are not translated EF-X321
    public override Task Month()
        => SpecFails.TranslationFailedAsync(() => base.Month());

    // Fails: DateOnly/TimeOnly/TimeSpan/DateTimeOffset members and methods are not translated EF-X321
    public override Task ToDateTime_constant_DateTime_with_property_TimeOnly()
        => SpecFails.TranslationFailedAsync(() => base.ToDateTime_constant_DateTime_with_property_TimeOnly());

    // Fails: DateOnly/TimeOnly/TimeSpan/DateTimeOffset members and methods are not translated EF-X321
    public override Task ToDateTime_property_with_constant_TimeOnly()
        => SpecFails.TranslationFailedAsync(() => base.ToDateTime_property_with_constant_TimeOnly());

    // Fails: DateOnly/TimeOnly/TimeSpan/DateTimeOffset members and methods are not translated EF-X321
    public override Task ToDateTime_property_with_property_TimeOnly()
        => SpecFails.TranslationFailedAsync(() => base.ToDateTime_property_with_property_TimeOnly());

    // Fails: DateOnly/TimeOnly/TimeSpan/DateTimeOffset members and methods are not translated EF-X321
    public override Task ToDateTime_with_complex_DateTime()
        => SpecFails.TranslationFailedAsync(() => base.ToDateTime_with_complex_DateTime());

    // Fails: DateOnly/TimeOnly/TimeSpan/DateTimeOffset members and methods are not translated EF-X321
    public override Task ToDateTime_with_complex_TimeOnly()
        => SpecFails.TranslationFailedAsync(() => base.ToDateTime_with_complex_TimeOnly());

    // Fails: DateOnly/TimeOnly/TimeSpan/DateTimeOffset members and methods are not translated EF-X321
    public override Task Year()
        => SpecFails.TranslationFailedAsync(() => base.Year());
    // </generated>

    private void AssertMql(params string[] expected)
        => Fixture.TestMqlLoggerFactory.AssertBaseline(expected);
}

#endif
