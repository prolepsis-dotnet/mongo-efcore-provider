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

public class TimeOnlyTranslationsMongoTest : TimeOnlyTranslationsTestBase<MongoBasicTypesQueryFixture>
{
    public TimeOnlyTranslationsMongoTest(MongoBasicTypesQueryFixture fixture)
        : base(fixture)
        => Fixture.TestMqlLoggerFactory.Clear();

    [ConditionalFact]
    public virtual void Check_all_tests_overridden()
        => TestHelpers.AssertAllMethodsOverridden(GetType());

    // <generated>
    // Fails: DateOnly/TimeOnly/TimeSpan/DateTimeOffset members and methods are not translated EF-X321
    public override Task AddHours()
        => SpecFails.TranslationFailedAsync(() => base.AddHours());

    // Fails: DateOnly/TimeOnly/TimeSpan/DateTimeOffset members and methods are not translated EF-X321
    public override Task AddMinutes()
        => SpecFails.TranslationFailedAsync(() => base.AddMinutes());

    // Fails: DateOnly/TimeOnly/TimeSpan/DateTimeOffset members and methods are not translated EF-X321
    public override Task Add_TimeSpan()
        => SpecFails.TranslationFailedAsync(() => base.Add_TimeSpan());

    // Fails: DateOnly/TimeOnly/TimeSpan/DateTimeOffset members and methods are not translated EF-X321
    public override Task FromDateTime_compared_to_constant()
        => SpecFails.TranslationFailedAsync(() => base.FromDateTime_compared_to_constant());

    // Fails: DateOnly/TimeOnly/TimeSpan/DateTimeOffset members and methods are not translated EF-X321
    public override Task FromDateTime_compared_to_parameter()
        => SpecFails.TranslationFailedAsync(() => base.FromDateTime_compared_to_parameter());

    // Fails: DateOnly/TimeOnly/TimeSpan/DateTimeOffset members and methods are not translated EF-X321
    public override Task FromDateTime_compared_to_property()
        => SpecFails.TranslationFailedAsync(() => base.FromDateTime_compared_to_property());

    // Fails: DateOnly/TimeOnly/TimeSpan/DateTimeOffset members and methods are not translated EF-X321
    public override Task FromTimeSpan_compared_to_parameter()
        => SpecFails.TranslationFailedAsync(() => base.FromTimeSpan_compared_to_parameter());

    // Fails: a TimeSpan is stored as text, which does not order as the values do, so this is refused EF-X321
    public override Task FromTimeSpan_compared_to_property()
        => SpecFails.TranslationFailedAsync(() => base.FromTimeSpan_compared_to_property());

    // Fails: DateOnly/TimeOnly/TimeSpan/DateTimeOffset members and methods are not translated EF-X321
    public override Task Hour()
        => SpecFails.TranslationFailedAsync(() => base.Hour());

    // Fails: DateOnly/TimeOnly/TimeSpan/DateTimeOffset members and methods are not translated EF-X321
    public override Task IsBetween()
        => SpecFails.TranslationFailedAsync(() => base.IsBetween());

    // Fails: DateOnly/TimeOnly/TimeSpan/DateTimeOffset members and methods are not translated EF-X321
    public override Task Microsecond()
        => SpecFails.TranslationFailedAsync(() => base.Microsecond());

    // Fails: DateOnly/TimeOnly/TimeSpan/DateTimeOffset members and methods are not translated EF-X321
    public override Task Millisecond()
        => SpecFails.TranslationFailedAsync(() => base.Millisecond());

    // Fails: DateOnly/TimeOnly/TimeSpan/DateTimeOffset members and methods are not translated EF-X321
    public override Task Minute()
        => SpecFails.TranslationFailedAsync(() => base.Minute());

    // Fails: DateOnly/TimeOnly/TimeSpan/DateTimeOffset members and methods are not translated EF-X321
    public override Task Nanosecond()
        => SpecFails.TranslationFailedAsync(() => base.Nanosecond());

    // Fails: a TimeSpan is stored as text, which does not order as the values do, so this is refused EF-X321
    public override Task Order_by_FromTimeSpan()
        => SpecFails.TranslationFailedAsync(() => base.Order_by_FromTimeSpan());

    // Fails: DateOnly/TimeOnly/TimeSpan/DateTimeOffset members and methods are not translated EF-X321
    public override Task Second()
        => SpecFails.TranslationFailedAsync(() => base.Second());

    // Fails: DateOnly/TimeOnly/TimeSpan/DateTimeOffset members and methods are not translated EF-X321
    public override Task Subtract()
        => SpecFails.TranslationFailedAsync(() => base.Subtract());
    // </generated>

    private void AssertMql(params string[] expected)
        => Fixture.TestMqlLoggerFactory.AssertBaseline(expected);
}

#endif
