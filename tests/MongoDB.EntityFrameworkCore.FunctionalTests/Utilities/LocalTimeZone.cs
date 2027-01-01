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

using System.Reflection;
using Xunit.v3;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;

/// <summary>
/// Puts this process in a time zone of its own, for what goes wrong only where the computer isn't on UTC. Every thread sees it, so a test that uses it has to be in the
/// <see cref="Collection"/>, which runs alone. That takes <c>[XUnitCollection]</c>: a plain <c>[Collection]</c> is the provider's attribute here, and xUnit ignores it.
/// </summary>
internal sealed class LocalTimeZone : IDisposable
{
    public const string Collection = "Tests in another time zone";

    public LocalTimeZone(int hoursAheadOfUtc)
    {
        if (TestContext.Current.TestCollection is not IXunitTestCollection { DisableParallelization: true })
            throw new InvalidOperationException($"A test that changes the time zone has to run alone: use [XUnitCollection({nameof(LocalTimeZone)}.{nameof(Collection)})].");

        var zone = TimeZoneInfo.CreateCustomTimeZone("Test", TimeSpan.FromHours(hoursAheadOfUtc), "Test", "Test");
        TimeZoneInfo.ClearCachedData();
        var cache = typeof(TimeZoneInfo).GetField("s_cachedData", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        cache.GetType().GetFields(BindingFlags.NonPublic | BindingFlags.Instance)
            .Single(f => f.FieldType == typeof(TimeZoneInfo) && f.Name.Contains("local", StringComparison.OrdinalIgnoreCase))
            .SetValue(cache, zone);

        // The names are not public. If they change, this says so, not a test that would pass on a computer in UTC.
        var time = new DateTime(2024, 7, 1, 12, 0, 0, DateTimeKind.Utc);
        if (time.ToLocalTime() - time != TimeSpan.FromHours(hoursAheadOfUtc))
            throw new InvalidOperationException("The local time zone could not be replaced.");
    }

    public void Dispose()
        => TimeZoneInfo.ClearCachedData();
}

[CollectionDefinition(LocalTimeZone.Collection, DisableParallelization = true)]
public class LocalTimeZoneCollection;
