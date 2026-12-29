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
using MongoDB.EntityFrameworkCore.Infrastructure;
using static MongoDB.EntityFrameworkCore.FunctionalTests.ComplexTypes.CompositionAssert;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.ComplexTypes;

/// <summary>
/// <c>ElementAt</c>, <c>ElementAtOrDefault</c> and <c>DefaultIfEmpty</c> read no projected VALUE. After a projected whole complex value the first two
/// return it, and <c>DefaultIfEmpty</c> stays refused with the whole-value message (documented as not supported): it has no translation even for a
/// scalar projection. Never wrong rows.
/// </summary>
[XUnitCollection("QueryTests")]
public class ComplexValueElementOperatorTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    private Func<MongoQueryProvider, List<string>> Run(Func<Composition.ShopContext, IEnumerable<string>> query,
        [System.Runtime.CompilerServices.CallerMemberName] string name = "")
    {
        var collections = Composition.Seed(database, name);
        return mode =>
        {
            using var db = Composition.Create(database, collections, mode);
            return query(db).ToList();
        };
    }

    [Fact]
    public void ElementAt_and_ElementAtOrDefault_return_a_whole_complex_value()
        => Native(
            Run(db =>
            {
                var billing = db.Clients.OrderBy(c => c.Name).Select(c => c.Billing);
                return
                [
                    Composition.Fmt(billing.ElementAt(1)),
                    Composition.Fmt(billing.ElementAtOrDefault(2)!),
                    billing.ElementAtOrDefault(9) is null ? "<null>" : "a row",
                    billing.ElementAtOrDefault(-1) is null ? "<null>" : "a row"
                ];
            }),
            "Rome/3/-/2", "Oslo/1/-/3", "<null>", "<null>");

    [Fact]
    public void DefaultIfEmpty_after_a_whole_complex_value_is_refused_in_every_mode()
    {
#if EF8 || EF9
        // EF8/EF9 reject DefaultIfEmpty over this projection before the provider sees it (EF's own message).
        var outcome = Throws<InvalidOperationException>("could not be translated");
#else
        var outcome = Throws<NotSupportedException>("A projected whole complex value cannot be the operand of 'DefaultIfEmpty'");
#endif
        Fails(
            Run(db =>
            [
                .. db.Clients.Where(c => c.Name == "none").Select(c => c.Billing).DefaultIfEmpty().ToList()
                    .Select(a => a is null ? "<null>" : Composition.Fmt(a))
            ]),
            outcome);
    }
}
