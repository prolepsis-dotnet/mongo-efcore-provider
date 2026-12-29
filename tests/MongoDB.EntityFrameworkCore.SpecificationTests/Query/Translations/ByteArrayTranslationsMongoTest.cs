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

namespace MongoDB.EntityFrameworkCore.SpecificationTests.Query.Translations;

public class ByteArrayTranslationsMongoTest : ByteArrayTranslationsTestBase<MongoBasicTypesQueryFixture>
{
    public ByteArrayTranslationsMongoTest(MongoBasicTypesQueryFixture fixture)
        : base(fixture)
        => Fixture.TestMqlLoggerFactory.Clear();

    [ConditionalFact]
    public virtual void Check_all_tests_overridden()
        => TestHelpers.AssertAllMethodsOverridden(GetType());

#if EF11
    public override async Task Any()
    {
        await base.Any();

        AssertMql(
            """
BasicTypesEntities.{ "$match" : { "$expr" : { "$gt" : [{ "$binarySize" : "$ByteArray" }, 0] } } }
""");
    }
#endif

    // <generated>
    // Fails: byte[] Contains with a column and SequenceEqual not translated EF-X323
    public override Task Contains_with_column()
        => SpecFails.TranslationFailedAsync(() => base.Contains_with_column());

    // Fails: byte[] is not supported as an array in LINQ EF-X322
    public override Task Contains_with_constant()
        => SpecFails.TranslationFailedAsync(() => base.Contains_with_constant());

    // Fails: byte[] is not supported as an array in LINQ EF-X322
    public override Task Contains_with_parameter()
        => SpecFails.TranslationFailedAsync(() => base.Contains_with_parameter());

    // Fails: byte[] is not supported as an array in LINQ EF-X322
    public override Task First()
        => SpecFails.TranslationFailedAsync(() => base.First());

    // Fails: byte[] is not supported as an array in LINQ EF-X322
    public override Task Index()
        => SpecFails.TranslationFailedAsync(() => base.Index());

    // Fails: byte[] Contains with a column and SequenceEqual not translated EF-X323
    public override Task SequenceEqual()
        => SpecFails.TranslationFailedAsync(() => base.SequenceEqual());
    // </generated>

    public override async Task Length()
    {
        await base.Length();

        AssertMql(
            """
BasicTypesEntities.{ "$match" : { "$expr" : { "$eq" : [{ "$binarySize" : "$ByteArray" }, 4] } } }
""");
    }

    private void AssertMql(params string[] expected)
        => Fixture.TestMqlLoggerFactory.AssertBaseline(expected);
}

#endif
