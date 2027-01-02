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

#if EF8
using System.Reflection;
using Microsoft.EntityFrameworkCore.Infrastructure;
#else
using System.Diagnostics.Metrics;
#endif
using Microsoft.EntityFrameworkCore;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.FunctionalTests.Entities.Guides;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;

namespace MongoDB.EntityFrameworkCore.FunctionalTests;

/// <summary>
/// EF Core counts queries for the whole process, so these tests run alone.
/// </summary>
[XUnitCollection(nameof(QueryMetricCollection))]
public class QueryMetricTests(ReadOnlySampleGuidesFixture fixture) : IClassFixture<ReadOnlySampleGuidesFixture>
{
    [Fact]
    public void Rows_count_as_one_query()
    {
        using var db = GuidesDbContext.Create(fixture.MongoDatabase);

        var before = TotalQueries();
        _ = db.Planets.ToList();

        Assert.Equal(1, TotalQueries() - before);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_single_value_counts_as_one_query(bool async)
    {
        using var db = GuidesDbContext.Create(fixture.MongoDatabase);

        var before = TotalQueries();
        _ = async ? await db.Planets.CountAsync() : db.Planets.Count();
        Assert.Equal(1, TotalQueries() - before);

        _ = async ? await db.Planets.SumAsync(p => p.orderFromSun) : db.Planets.Sum(p => p.orderFromSun);
        Assert.Equal(2, TotalQueries() - before);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failed_single_value_counts_as_one_query(bool async)
    {
        using var db = GuidesDbContext.Create(fixture.MongoDatabase);

        var before = TotalQueries();
        if (async)
        {
            await Assert.ThrowsAsync<MongoCommandException>(() => db.Planets.CountAsync(p => 10 % (p.orderFromSun - 3) == 99));
        }
        else
        {
            Assert.Throws<MongoCommandException>(() => db.Planets.Count(p => 10 % (p.orderFromSun - 3) == 99));
        }

        Assert.Equal(1, TotalQueries() - before);
    }

#if EF8
    // EF8 has no meter, and its event counter publishes only on a timer.
    private static long TotalQueries()
        => (long)typeof(EntityFrameworkEventSource).GetField("_totalQueries", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(EntityFrameworkEventSource.Log)!;
#else
    private static long TotalQueries()
    {
        long? total = null;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == "Microsoft.EntityFrameworkCore"
                && instrument.Name == "microsoft.entityframeworkcore.queries")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => total = value);
        listener.Start();
        listener.RecordObservableInstruments();

        return total ?? throw new InvalidOperationException("EF Core did not publish its query metric.");
    }
#endif
}

[CollectionDefinition(nameof(QueryMetricCollection), DisableParallelization = true)]
public class QueryMetricCollection;
