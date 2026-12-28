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

// A HasQueryFilter on an entity reached through reference navigations or joins must be applied (or the query refused), never silently dropped.
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Extensions;
using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;
using Xunit;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Query;

[XUnitCollection("QueryTests")]
public class QueryFilterJoinedEntityTests(TemporaryDatabaseFixture database)
    : IClassFixture<TemporaryDatabaseFixture>
{
    public class Root { public string Id { get; set; } = null!; public string? MidId { get; set; } public Mid? Mid { get; set; } public string Tenant { get; set; } = "low"; }
    public class Mid { public string Id { get; set; } = null!; public string Tenant { get; set; } = null!; public string? SecretId { get; set; } public Secret? Secret { get; set; } public string Label { get; set; } = ""; public List<Note> Notes { get; set; } = []; }
    public class Note { public string Id { get; set; } = null!; public string Tenant { get; set; } = null!; public string? MidId { get; set; } public string Text { get; set; } = ""; }
    public class Secret { public string Id { get; set; } = null!; public string Tenant { get; set; } = null!; public string Canary { get; set; } = null!; }

    // Required variants (non-nullable FKs => EF emits Queryable.Join instead of LeftJoin).
    public class RRoot { public string Id { get; set; } = null!; public string MidId { get; set; } = null!; public RMid Mid { get; set; } = null!; }
    public class RMid { public string Id { get; set; } = null!; public string Tenant { get; set; } = null!; public string SecretId { get; set; } = null!; public RSecret Secret { get; set; } = null!; }
    public class RSecret { public string Id { get; set; } = null!; public string Tenant { get; set; } = null!; public string Canary { get; set; } = null!; }

    private class Ctx(DbContextOptions options, string suffix, bool filters) : DbContext(options)
    {
        public DbSet<Root> Roots { get; set; } = null!;
        public DbSet<Mid> Mids { get; set; } = null!;
        public DbSet<Secret> Secrets { get; set; } = null!;
        public DbSet<Note> Notes { get; set; } = null!;
        public DbSet<RRoot> RRoots { get; set; } = null!;
        public DbSet<RMid> RMids { get; set; } = null!;
        public DbSet<RSecret> RSecrets { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder mb)
        {
            mb.Entity<Root>(b => { b.ToCollection("roots" + suffix); b.HasOne(x => x.Mid).WithMany().HasForeignKey(x => x.MidId); });
            mb.Entity<Mid>(b => { b.ToCollection("mids" + suffix); b.HasOne(x => x.Secret).WithMany().HasForeignKey(x => x.SecretId); if (filters) b.HasQueryFilter(x => x.Tenant == "low"); });
            mb.Entity<Note>(b => { b.ToCollection("notes" + suffix); b.HasOne<Mid>().WithMany(m => m.Notes).HasForeignKey(x => x.MidId); if (filters) b.HasQueryFilter(x => x.Tenant == "low"); });
            mb.Entity<Secret>(b => { b.ToCollection("secrets" + suffix); if (filters) b.HasQueryFilter(x => x.Tenant == "low"); });
            mb.Entity<RRoot>(b => { b.ToCollection("rroots" + suffix); b.HasOne(x => x.Mid).WithMany().HasForeignKey(x => x.MidId).IsRequired(); });
            mb.Entity<RMid>(b => { b.ToCollection("rmids" + suffix); b.HasOne(x => x.Secret).WithMany().HasForeignKey(x => x.SecretId).IsRequired(); if (filters) b.HasQueryFilter(x => x.Tenant == "low"); });
            mb.Entity<RSecret>(b => { b.ToCollection("rsecrets" + suffix); if (filters) b.HasQueryFilter(x => x.Tenant == "low"); });
        }
    }

    private Ctx Create(bool filters = true)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var options = new DbContextOptionsBuilder<Ctx>()
            .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName,
                b => b.UseQueryProvider(MongoQueryProvider.NativeOnly))
            .ReplaceService<IModelCacheKeyFactory, IgnoreCacheKeyFactory>()
            .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options;
        using (var seed = new Ctx(options, suffix, false))
        {
            // r1: mid owned by other tenant -> secret owner. r2: mid low, secret owner. r3: all low.
            seed.AddRange(
                new Root { Id = "r1", MidId = "m1" }, new Root { Id = "r2", MidId = "m2" }, new Root { Id = "r3", MidId = "m3" },
                new Mid { Id = "m1", Tenant = "owner", SecretId = "s1", Label = "OWNER-MID" },
                new Mid { Id = "m2", Tenant = "low", SecretId = "s2", Label = "low-mid2" },
                new Mid { Id = "m3", Tenant = "low", SecretId = "s3", Label = "low-mid3" },
                new Note { Id = "n2o", Tenant = "owner", MidId = "m2", Text = "OWNER-NOTE" }, new Note { Id = "n2l", Tenant = "low", MidId = "m2", Text = "low-note" },
                new Secret { Id = "s1", Tenant = "owner", Canary = "OWNER-CANARY" },
                new Secret { Id = "s2", Tenant = "owner", Canary = "OWNER-CANARY-2" },
                new Secret { Id = "s3", Tenant = "low", Canary = "low-canary" },
                new RRoot { Id = "r1", MidId = "m1" }, new RRoot { Id = "r2", MidId = "m2" }, new RRoot { Id = "r3", MidId = "m3" },
                new RMid { Id = "m1", Tenant = "owner", SecretId = "s1" },
                new RMid { Id = "m2", Tenant = "low", SecretId = "s2" },
                new RMid { Id = "m3", Tenant = "low", SecretId = "s3" },
                new RSecret { Id = "s1", Tenant = "owner", Canary = "OWNER-CANARY" },
                new RSecret { Id = "s2", Tenant = "owner", Canary = "OWNER-CANARY-2" },
                new RSecret { Id = "s3", Tenant = "low", Canary = "low-canary" });
            seed.SaveChanges();
        }

        return new Ctx(options, suffix, filters);
    }

    private static void NoOwner(IEnumerable<string?> values) => Assert.DoesNotContain(values, v => v != null && v.Contains("OWNER", StringComparison.Ordinal));

    // ----- controls -----
    [Fact] public void Control_direct_secrets_filtered() { using var db = Create(); Assert.Equal(["s3"], db.Secrets.Select(s => s.Id).ToList()); }
    [Fact] public void Control_direct_mids_filtered() { using var db = Create(); Assert.Equal(["m2", "m3"], db.Mids.Select(m => m.Id).OrderBy(x => x).ToList()); }

    // ----- one hop -----
    [Fact] public void OneHop_Select_secret_through_mid() { using var db = Create(); NoOwner(db.Mids.Select(m => m.Secret!.Canary).ToList()); }
    [Fact] public void OneHop_Include_is_refused() { using var db = Create(); Assert.Throws<NativeTranslationNotSupportedException>(() => db.Mids.Include(m => m.Secret).ToList()); }

    // ----- two hops, optional navigations -----
    [Fact] public void TwoHop_optional_Select_scalar() { using var db = Create(); NoOwner(db.Roots.Select(r => r.Mid!.Secret!.Canary).ToList()); }
    [Fact] public void TwoHop_optional_Select_mid_label() { using var db = Create(); NoOwner(db.Roots.Select(r => r.Mid!.Label).ToList()); }
    [Fact] public void TwoHop_optional_Select_mid_secret_tuple() { using var db = Create(); NoOwner(db.Roots.Select(r => new { r.Mid!.Label, r.Mid.Secret!.Canary }).ToList().SelectMany(x => new[] { x.Label, x.Canary })); }
    [Fact] public void TwoHop_optional_Include_ThenInclude_is_refused() { using var db = Create(); Assert.Throws<NativeTranslationNotSupportedException>(() => db.Roots.Include(x => x.Mid).ThenInclude(m => m!.Secret).OrderBy(x => x.Id).ToList()); }
    [Fact] public void TwoHop_optional_Where_oracle() { using var db = Create(); Assert.Equal(0, db.Roots.Count(r => r.Mid!.Secret!.Canary == "OWNER-CANARY")); }
    [Fact] public void TwoHop_optional_Where_oracle_StartsWith() { using var db = Create(); Assert.Empty(db.Roots.Where(r => r.Mid!.Secret!.Canary.StartsWith("OWNER")).ToList()); }
    [Fact] public void TwoHop_optional_Where_then_Include_is_refused() { using var db = Create(); Assert.Throws<NativeTranslationNotSupportedException>(() => db.Roots.Where(x => x.Id == "r1").Include(x => x.Mid).ThenInclude(m => m!.Secret).ToList()); }
    [Fact] public void TwoHop_optional_Any_oracle() { using var db = Create(); Assert.False(db.Roots.Any(r => r.Mid!.Secret!.Canary == "OWNER-CANARY-2")); }
    [Fact] public void TwoHop_optional_Where_mid_tenant_oracle() { using var db = Create(); Assert.Empty(db.Roots.Where(r => r.Mid!.Tenant == "owner").ToList()); }
    // r1's and r2's secrets are filtered out, so both sort as null. By the real values r1 would come first.
    [Fact] public void TwoHop_optional_OrderBy_secret() { using var db = Create(); Assert.Equal(["r2", "r1", "r3"], db.Roots.OrderBy(r => r.Mid!.Secret!.Canary).ThenByDescending(r => r.Id).Select(r => r.Id).ToList()); }
    [Fact] public void TwoHop_optional_FirstOrDefault_include_is_refused() { using var db = Create(); Assert.Throws<NativeTranslationNotSupportedException>(() => db.Roots.Include(x => x.Mid).ThenInclude(m => m!.Secret).FirstOrDefault(x => x.Id == "r2")); }

    // ----- mixed reference + collection hops, explicit joins, three entities -----
    [Fact] public void Mixed_Include_Mid_ThenInclude_Notes_is_refused() { using var db = Create(); Assert.Throws<NativeTranslationNotSupportedException>(() => db.Roots.Include(x => x.Mid).ThenInclude(m => m!.Notes).OrderBy(x => x.Id).ToList()); }
    [Fact] public void Mixed_Select_notes_through_mid_is_refused() { using var db = Create(); Assert.Throws<InvalidOperationException>(() => db.Roots.SelectMany(r => r.Mid!.Notes).Select(n => n.Text).ToList()); }
    [Fact] public void Mixed_Where_notes_is_refused() { using var db = Create(); Assert.Throws<NativeTranslationNotSupportedException>(() => db.Roots.Count(r => r.Mid!.Notes.Any(n => n.Text == "low-note"))); }
    [Fact] public void Explicit_Join_one() { using var db = Create(); NoOwner(db.Roots.Join(db.Mids, r => r.MidId, m => m.Id, (r, m) => m.Label).ToList()); }
    [Fact] public void Explicit_Join_two() { using var db = Create(); NoOwner(db.Roots.Join(db.Mids, r => r.MidId, m => m.Id, (r, m) => m).Join(db.Secrets, m => m.SecretId, s => s.Id, (m, s) => s.Canary).ToList()); }
    [Fact] public void Explicit_GroupJoin_two_is_refused() { using var db = Create(); Assert.Throws<InvalidOperationException>(() => db.Roots.GroupJoin(db.Mids, r => r.MidId, m => m.Id, (r, ms) => new { r.Id, Labels = ms.Select(m => m.Label).ToList() }).ToList()); }
    [Fact] public void Subquery_over_filtered_secrets_is_refused() { using var db = Create(); Assert.Throws<NativeTranslationNotSupportedException>(() => db.Roots.Where(r => db.Secrets.Any(s => s.Id == "s1")).ToList()); }

    // ----- two hops, required navigations -----
    [Fact] public void TwoHop_required_Select_scalar() { using var db = Create(); NoOwner(db.RRoots.Select(r => r.Mid.Secret.Canary).ToList()); }
    [Fact] public void TwoHop_required_Include_ThenInclude_is_refused() { using var db = Create(); Assert.Throws<NativeTranslationNotSupportedException>(() => db.RRoots.Include(x => x.Mid).ThenInclude(m => m.Secret).OrderBy(x => x.Id).ToList()); }
    [Fact] public void TwoHop_required_Where_oracle() { using var db = Create(); Assert.Equal(0, db.RRoots.Count(r => r.Mid.Secret.Canary == "OWNER-CANARY")); }
    [Fact] public void TwoHop_required_Where_oracle_other() { using var db = Create(); Assert.Equal(0, db.RRoots.Count(r => r.Mid.Secret.Canary == "OWNER-CANARY-2")); }

    // ----- no filters: results unchanged (sanity: probe model really joins) -----
    [Fact] public void NoFilters_TwoHop_Select() { using var db = Create(filters: false); Assert.Equal(["OWNER-CANARY", "OWNER-CANARY-2", "low-canary"], db.Roots.Select(r => r.Mid!.Secret!.Canary).ToList().OrderBy(x => x, StringComparer.Ordinal)); }
    [Fact] public void NoFilters_TwoHop_Include() { using var db = Create(filters: false); var r = db.Roots.Include(x => x.Mid).ThenInclude(m => m!.Secret).OrderBy(x => x.Id).ToList(); Assert.Equal("OWNER-CANARY", r[0].Mid!.Secret!.Canary); }
}
