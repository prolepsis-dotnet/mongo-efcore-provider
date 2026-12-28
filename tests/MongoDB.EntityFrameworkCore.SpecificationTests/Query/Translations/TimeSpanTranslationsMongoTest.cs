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

public class TimeSpanTranslationsMongoTest : TimeSpanTranslationsTestBase<MongoBasicTypesQueryFixture>
{
    public TimeSpanTranslationsMongoTest(MongoBasicTypesQueryFixture fixture)
        : base(fixture)
        => Fixture.TestMqlLoggerFactory.Clear();

    [ConditionalFact]
    public virtual void Check_all_tests_overridden()
        => TestHelpers.AssertAllMethodsOverridden(GetType());

    // <generated>
    // Fails: DateOnly/TimeOnly/TimeSpan/DateTimeOffset members and methods are not translated EF-X321
    public override Task Hours()
        => SpecFails.TranslationFailedAsync(() => base.Hours());

    // Fails: DateOnly/TimeOnly/TimeSpan/DateTimeOffset members and methods are not translated EF-X321
    public override Task Microseconds()
        => SpecFails.TranslationFailedAsync(() => base.Microseconds());

    // Fails: DateOnly/TimeOnly/TimeSpan/DateTimeOffset members and methods are not translated EF-X321
    public override Task Milliseconds()
        => SpecFails.TranslationFailedAsync(() => base.Milliseconds());

    // Fails: DateOnly/TimeOnly/TimeSpan/DateTimeOffset members and methods are not translated EF-X321
    public override Task Minutes()
        => SpecFails.TranslationFailedAsync(() => base.Minutes());

    // Fails: DateOnly/TimeOnly/TimeSpan/DateTimeOffset members and methods are not translated EF-X321
    public override Task Nanoseconds()
        => SpecFails.TranslationFailedAsync(() => base.Nanoseconds());

    // Fails: DateOnly/TimeOnly/TimeSpan/DateTimeOffset members and methods are not translated EF-X321
    public override Task Seconds()
        => SpecFails.TranslationFailedAsync(() => base.Seconds());
    // </generated>

    private void AssertMql(params string[] expected)
        => Fixture.TestMqlLoggerFactory.AssertBaseline(expected);
}

#endif
