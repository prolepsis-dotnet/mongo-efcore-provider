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

using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Events;
using MongoDB.EntityFrameworkCore.Extensions;

namespace MongoDB.EntityFrameworkCore.FunctionalTests.Update;

/// <summary>
/// Row versions are counters, so a version that a context generated but did not store is the one the next writer stores. A context that kept
/// it would match that writer's document, and overwrite a change it has never seen.
/// </summary>
public class RowVersionReuseTests(TemporaryDatabaseFixture database) : IClassFixture<TemporaryDatabaseFixture>
{
    public abstract class Post
    {
        public int Id { get; set; }
        public string Title { get; set; } = "";
        public string Body { get; set; } = "";
        public double Number { get; set; }
    }

    public class IntPost : Post
    {
        public int Version { get; set; }
    }

    public class BytesPost : Post
    {
        public byte[] Version { get; set; }
    }

    private sealed class SuppressConflicts(Action<EntityEntry>? resolve = null) : SaveChangesInterceptor
    {
        public bool Enabled { get; set; } = true;

        public override InterceptionResult ThrowingConcurrencyException(
            ConcurrencyExceptionEventData eventData, InterceptionResult result)
        {
            if (!Enabled)
            {
                return result;
            }

            foreach (var entry in eventData.Entries)
            {
                resolve?.Invoke(entry);
            }

            return InterceptionResult.Suppress();
        }

        public override ValueTask<InterceptionResult> ThrowingConcurrencyExceptionAsync(
            ConcurrencyExceptionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
            => new(ThrowingConcurrencyException(eventData, result));
    }

    private sealed class PostContext<T>(DbContextOptions options, string collection) : DbContext(options) where T : Post
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<T>().ToCollection(collection).Property("Version").IsRowVersion();
    }

    // The documents of one test, and contexts to change them with.
    private sealed class Posts<T>(TemporaryDatabaseFixture database) where T : Post, new()
    {
        private readonly string _collection = "Posts" + Guid.NewGuid().ToString("N");

        public Posts<T> Seed(int count = 1)
        {
            using var db = CreateContext();
            db.AddRange(Enumerable.Range(1, count).Select(id => new T { Id = id, Title = "title", Body = "body" }));
            db.SaveChanges();
            return this;
        }

        public DbContext CreateContext(params IInterceptor[] interceptors)
            => new PostContext<T>(
                new DbContextOptionsBuilder()
                    .UseMongoDB(database.Client, database.MongoDatabase.DatabaseNamespace.DatabaseName)
                    .ReplaceService<IModelCacheKeyFactory, IgnoreCacheKeyFactory>()
                    .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                    .AddInterceptors(interceptors)
                    .Options,
                _collection);

        // Another context changes the body of one document.
        public void SaveFromElsewhere(int id = 1, string body = "other")
        {
            using var db = CreateContext();
            db.Set<T>().Single(p => p.Id == id).Body = body;
            db.SaveChanges();
        }

        public string Stored(int id = 1)
        {
            using var db = CreateContext();
            var post = db.Set<T>().Single(p => p.Id == id);
            return post.Title + "/" + post.Body;
        }
    }

    private static Task<int> SaveAsync(DbContext db, bool async)
        => async ? db.SaveChangesAsync() : Task.FromResult(db.SaveChanges());

    private static async Task AssertConflictAsync(DbContext db, bool async)
        => await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => SaveAsync(db, async));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Save_after_a_suppressed_conflict_is_a_conflict(bool async)
    {
        await Run<IntPost>();
        await Run<BytesPost>();

        async Task Run<T>() where T : Post, new()
        {
            var posts = new Posts<T>(database).Seed();
            var suppress = new SuppressConflicts();
            using var db = posts.CreateContext(suppress);
            var post = db.Set<T>().Single();
            posts.SaveFromElsewhere();

            post.Title = "first";
            Assert.Equal(1, await SaveAsync(db, async));
            Assert.Equal("title/other", posts.Stored());

            suppress.Enabled = false;
            post.Body = "second";
            await AssertConflictAsync(db, async);
            Assert.Equal("title/other", posts.Stored());
        }
    }

    // Entries that the interceptor has brought up to date have seen the other writer's change.
    [Theory]
    [InlineData("reload", 1, false)]
    [InlineData("reload", 1, true)]
    [InlineData("reload", 2, false)]
    [InlineData("database wins", 1, false)]
    [InlineData("database wins", 2, false)]
    [InlineData("original values", 1, false)]
    [InlineData("original values", 2, true)]
    public async Task Save_after_an_interceptor_resolved_the_conflict_succeeds(string resolution, int otherSaves, bool async)
    {
        await Run<IntPost>();
        await Run<BytesPost>();

        async Task Run<T>() where T : Post, new()
        {
            var posts = new Posts<T>(database).Seed();
            using var db = posts.CreateContext(new SuppressConflicts(entry =>
            {
                if (resolution == "reload")
                {
                    entry.Reload();
                    return;
                }

                var values = entry.GetDatabaseValues()!;
                if (resolution == "database wins")
                {
                    entry.CurrentValues.SetValues(values);
                }

                entry.OriginalValues.SetValues(values);
            }));
            var post = db.Set<T>().Single();
            for (var i = 0; i < otherSaves; i++)
            {
                posts.SaveFromElsewhere(body: "other" + i);
            }

            post.Title = "first";
            await SaveAsync(db, async);

            // Would be a suppressed conflict again if the version was not kept, and not be stored.
            post.Title = "second";
            await SaveAsync(db, async);
            Assert.Equal("second/other" + (otherSaves - 1), posts.Stored());

            // It is still not allowed to overwrite a later change.
            posts.SaveFromElsewhere(body: "later");
            post.Body = "mine";
            await SaveAsync(db, async);
            Assert.Equal("second/later", posts.Stored());
        }
    }

    // The server says how many updates matched, not which.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_the_entity_with_the_suppressed_conflict_conflicts_again(bool async)
    {
        var posts = new Posts<IntPost>(database).Seed(4);
        var suppress = new SuppressConflicts();
        using var db = posts.CreateContext(suppress);
        var tracked = db.Set<IntPost>().OrderBy(p => p.Id).ToList();
        posts.SaveFromElsewhere(id: 2);

        tracked[0].Title = "first";
        tracked[0].Number = double.NaN; // Not equal to itself.
        tracked[1].Title = "first";
        db.Remove(tracked[2]);
        db.Add(new IntPost { Id = 3, Title = "replaced", Body = "body" });
        Assert.Equal(3, await SaveAsync(db, async));

        suppress.Enabled = false;
        foreach (var post in db.Set<IntPost>().Local.ToList())
        {
            post.Body = "second";
            if (post.Id == 2)
            {
                await AssertConflictAsync(db, async);
                db.Entry(post).State = EntityState.Detached;
            }
            else
            {
                Assert.Equal(1, await SaveAsync(db, async));
            }
        }

        Assert.Equal(["first/second", "title/other", "replaced/second", "title/second"], Enumerable.Range(1, 4).Select(posts.Stored));
    }

    private class KeyedPost
    {
        public int Id { get; set; }
        public string Area { get; set; } = "";
        public string Title { get; set; } = "";
        public int Version { get; set; }
    }

    private sealed class KeyedPostContext(DbContextOptions options, string collection) : DbContext(options)
    {
        public DbSet<KeyedPost> Posts { get; init; }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<KeyedPost>(b =>
            {
                b.ToCollection(collection).HasKey(p => new { p.Id, p.Area });
                b.Property(p => p.Version).IsRowVersion();
            });
    }

    // Which updates were stored is worked out from the documents. Read anywhere else than where the save wrote them, they would be old ones.
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Documents_of_a_suppressed_conflict_are_read_by_key_where_the_save_wrote_them(bool inTransaction, bool async)
    {
        var collection = "KeyedPosts" + Guid.NewGuid().ToString("N");
        var commands = new ConcurrentQueue<BsonDocument>();
        var settings = database.Client.Settings.Clone();
        settings.ClusterConfigurator += builder => builder.Subscribe<CommandStartedEvent>(e =>
        {
            if (e.CommandName is "update" or "find")
            {
                commands.Enqueue(e.Command.DeepClone().AsBsonDocument);
            }
        });
        if (!inTransaction)
        {
            settings.ReadPreference = ReadPreference.SecondaryPreferred; // A transaction can only read from the primary.
        }

        using var client = new MongoClient(settings);

        using (var seed = CreateContext(database.Client))
        {
            seed.AddRange(new KeyedPost { Id = 1, Area = "a" }, new KeyedPost { Id = 2, Area = "b" });
            seed.SaveChanges();
        }

        using var db = CreateContext(client, new SuppressConflicts());
        db.Database.AutoTransactionBehavior = AutoTransactionBehavior.Never;
        var tracked = db.Posts.OrderBy(p => p.Id).ToList();
        using (var other = CreateContext(database.Client))
        {
            other.Posts.Single(p => p.Id == 2).Title = "other";
            other.SaveChanges();
        }

        using var transaction = inTransaction ? db.Database.BeginTransaction() : null;
        tracked.ForEach(p => p.Title = "mine");
        await SaveAsync(db, async);

        Assert.Equal(["update", "find"], commands.Select(c => c.GetElement(0).Name));
        var (update, find) = (commands.First(), commands.Last());
        var ids = database.MongoDatabase.GetCollection<BsonDocument>(collection).Find(FilterDefinition<BsonDocument>.Empty).ToList()
            .Select(d => d["_id"]).Order();
        Assert.Equal(new BsonDocument("_id", new BsonDocument("$in", new BsonArray(ids))), find["filter"]);
        Assert.Equal(update["lsid"], find["lsid"]);
        Assert.Equal(inTransaction, find.Contains("txnNumber"));
        Assert.False(find.Contains("$readPreference")); // Not sent for the primary.
        if (inTransaction)
        {
            Assert.Equal(update["txnNumber"], find["txnNumber"]);
        }

        KeyedPostContext CreateContext(IMongoClient mongoClient, params IInterceptor[] interceptors)
            => new(
                new DbContextOptionsBuilder()
                    .UseMongoDB(mongoClient, database.MongoDatabase.DatabaseNamespace.DatabaseName)
                    .ReplaceService<IModelCacheKeyFactory, IgnoreCacheKeyFactory>()
                    .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                    .AddInterceptors(interceptors)
                    .Options,
                collection);
    }

    // It can't be told which of the two was stored, so neither may be saved again without a conflict.
    [Fact]
    public void Suppressed_conflict_with_a_document_that_holds_the_same_values_is_a_conflict_again()
    {
        var posts = new Posts<IntPost>(database).Seed(2);
        var suppress = new SuppressConflicts();
        using var db = posts.CreateContext(suppress);
        var tracked = db.Set<IntPost>().OrderBy(p => p.Id).ToList();
        posts.SaveFromElsewhere(id: 2, body: "same");

        tracked.ForEach(p => p.Body = "same");
        db.SaveChanges();

        suppress.Enabled = false;
        foreach (var post in tracked)
        {
            post.Title = "second";
            Assert.Throws<DbUpdateConcurrencyException>(() => db.SaveChanges());
            db.Entry(post).State = EntityState.Detached;
        }
    }

    [Theory]
    [InlineData("rollback", 0, false)]
    [InlineData("rollback", 1, false)]
    [InlineData("rollback", 1, true)]
    [InlineData("rollback", 2, false)]
    [InlineData("dispose", 1, false)]
    [InlineData("dispose", 1, true)]
    [InlineData("abort, then detach", 1, false)]
    [InlineData("detach, then abort", 1, false)]
    [InlineData("detach, then abort", 1, true)]
    [InlineData("detach, then dispose session", 1, false)]
    [InlineData("owner rolls back", 1, false)]
    public async Task Save_after_a_transaction_that_was_not_committed_is_a_conflict(string end, int otherSaves, bool async)
    {
        await Run<IntPost>();
        await Run<BytesPost>();

        async Task Run<T>() where T : Post, new()
        {
            var posts = new Posts<T>(database).Seed();
            using var db = posts.CreateContext();
            var post = db.Set<T>().Single();

            await InTransactionAsync(db, posts.CreateContext, end, async, async () =>
            {
                post.Title = "one";
                await SaveAsync(db, async);
                post.Title = "two";
                await SaveAsync(db, async);
            });

            // Two saves were rolled back, so the second save elsewhere stores the version that was generated last.
            for (var i = 0; i <= otherSaves; i++)
            {
                posts.SaveFromElsewhere(body: "other" + i);
            }

            post.Body = "mine";
            await AssertConflictAsync(db, async);
            Assert.Equal("title/other" + otherSaves, posts.Stored());
        }
    }

    [Theory]
    [InlineData("commit", false)]
    [InlineData("commit", true)]
    [InlineData("commit session, then detach", false)]
    [InlineData("detach, then commit session", false)]
    [InlineData("detach, then commit session", true)]
    [InlineData("owner commits", false)]
    public async Task Save_after_a_committed_transaction_succeeds(string end, bool async)
    {
        var posts = new Posts<IntPost>(database).Seed();
        using var db = posts.CreateContext();
        var post = db.Set<IntPost>().Single();

        await InTransactionAsync(db, posts.CreateContext, end, async, async () =>
        {
            post.Title = "one";
            await SaveAsync(db, async);
        });

        post.Body = "mine";
        Assert.Equal(1, await SaveAsync(db, async));
        Assert.Equal("one/mine", posts.Stored());
        Assert.Equal(3, post.Version);
    }

    private async Task InTransactionAsync(
        DbContext db, Func<IInterceptor[], DbContext> createContext, string end, bool async, Func<Task> save)
    {
        if (end is "commit" or "rollback" or "dispose")
        {
            await using var transaction = async ? await db.Database.BeginTransactionAsync() : db.Database.BeginTransaction();
            await save();
            switch (end, async)
            {
                case ("commit", false): transaction.Commit(); break;
                case ("commit", true): await transaction.CommitAsync(); break;
                case ("rollback", false): transaction.Rollback(); break;
                case ("rollback", true): await transaction.RollbackAsync(); break;
                case ("dispose", false): transaction.Dispose(); break;
            }

            return;
        }

        if (end.StartsWith("owner", StringComparison.Ordinal))
        {
            using var owner = createContext([]);
            using var transaction = owner.Database.BeginTransaction();
            using (db.Database.UseTransaction(transaction))
            {
                await save();
            }

            if (end == "owner commits")
            {
                transaction.Commit();
            }
            else
            {
                transaction.Rollback();
            }

            return;
        }

        using var session = database.Client.StartSession();
        session.StartTransaction();
        var joined = db.Database.UseTransaction(session)!;
        await save();
        switch (end)
        {
            case "abort, then detach": session.AbortTransaction(); joined.Dispose(); break;
            case "detach, then abort": joined.Dispose(); session.AbortTransaction(); break;
            case "detach, then dispose session": joined.Dispose(); break;
            case "commit session, then detach": session.CommitTransaction(); joined.Dispose(); break;
            case "detach, then commit session": joined.Dispose(); session.CommitTransaction(); break;
            default: throw new ArgumentException(end);
        }
    }

    // The entities of a disposed context can't be changed any more, and don't need to be.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Transaction_can_be_rolled_back_when_a_context_that_saved_in_it_is_disposed(bool async)
    {
        var posts = new Posts<IntPost>(database).Seed(2);
        var owner = posts.CreateContext();
        var ownersPost = owner.Set<IntPost>().Single(p => p.Id == 1);
        var transaction = owner.Database.BeginTransaction();
        ownersPost.Title = "rolled back";
        owner.SaveChanges();

        using (var other = posts.CreateContext())
        {
            other.Database.UseTransaction(transaction);
            other.Set<IntPost>().Single(p => p.Id == 2).Title = "rolled back";
            other.SaveChanges();
        }

        // Rolls back.
        if (async)
        {
            await transaction.DisposeAsync();
        }
        else
        {
            transaction.Dispose();
        }

        posts.SaveFromElsewhere();
        ownersPost.Body = "mine";
        await AssertConflictAsync(owner, async);
        await owner.DisposeAsync();
        Assert.Equal(["title/other", "title/body"], new[] { posts.Stored(), posts.Stored(2) });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Context_with_an_open_transaction_can_be_disposed(bool async)
    {
        var posts = new Posts<IntPost>(database).Seed();
        var db = posts.CreateContext();
        db.Database.BeginTransaction();
        db.Set<IntPost>().Single().Title = "rolled back";
        db.SaveChanges();

        if (async)
        {
            await db.DisposeAsync();
        }
        else
        {
            db.Dispose();
        }

        Assert.Equal("title/body", posts.Stored());
    }

    [Fact]
    public void Save_of_a_new_entity_that_was_rolled_back_does_not_overwrite_another_with_its_key()
    {
        var posts = new Posts<IntPost>(database).Seed();
        using var db = posts.CreateContext();
        var post = new IntPost { Id = 9, Title = "mine" };
        using (var transaction = db.Database.BeginTransaction())
        {
            db.Add(post);
            db.SaveChanges();
            transaction.Rollback();
        }

        using (var other = posts.CreateContext())
        {
            other.Add(new IntPost { Id = 9, Title = "other", Body = "other" });
            other.SaveChanges();
        }

        post.Body = "mine";
        Assert.Throws<DbUpdateConcurrencyException>(() => db.SaveChanges());
        Assert.Equal("other/other", posts.Stored(9));
    }

    // acceptAllChangesOnSuccess: false is how EF Core lets a rolled back save be tried again.
    [Fact]
    public void Save_that_was_rolled_back_before_its_changes_were_accepted_can_be_repeated()
    {
        var posts = new Posts<IntPost>(database).Seed();
        using var db = posts.CreateContext();
        var post = db.Set<IntPost>().Single();
        post.Title = "mine";
        using (var transaction = db.Database.BeginTransaction())
        {
            db.SaveChanges(acceptAllChangesOnSuccess: false);
            transaction.Rollback();
        }

        Assert.Equal(1, db.SaveChanges());
        Assert.Equal("mine/body", posts.Stored());
        Assert.Equal(2, post.Version);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Save_after_a_failed_commit_is_refused_and_stores_nothing(bool async)
    {
        var posts = new Posts<IntPost>(database).Seed();
        using var db = posts.CreateContext();

        // A replica set with one member can't confirm a write on two.
        db.Database.BeginTransaction(new TransactionOptions(writeConcern: new WriteConcern(2, wTimeout: TimeSpan.FromMilliseconds(200))));
        db.Add(new IntPost { Id = 2 });
        await SaveAsync(db, async);
        await Assert.ThrowsAnyAsync<MongoException>(async () =>
        {
            if (async)
            {
                await db.Database.CommitTransactionAsync();
            }
            else
            {
                db.Database.CommitTransaction();
            }
        });

        db.ChangeTracker.Clear();
        db.Add(new IntPost { Id = 10 });
        db.Add(new IntPost { Id = 1 });
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => SaveAsync(db, async));
        Assert.Contains("is no longer active", exception.Message);

        using var check = posts.CreateContext();
        Assert.False(check.Set<IntPost>().Any(p => p.Id == 10));
    }

    // "Client wins", as in the EF Core documentation: only the original values are taken from the database, so the
    // body of the other writer is overwritten on purpose. The third context has not seen any of that.
    [Fact]
    public void Version_stored_after_a_resolved_conflict_is_new()
    {
        Run<IntPost>();
        Run<BytesPost>();

        void Run<T>() where T : Post, new()
        {
            var posts = new Posts<T>(database).Seed();
            using var db = posts.CreateContext();
            var post = db.Set<T>().Single();
            posts.SaveFromElsewhere();
            using var third = posts.CreateContext();
            var thirdPost = third.Set<T>().Single();

            post.Title = "mine";
            var entry = Assert.Throws<DbUpdateConcurrencyException>(() => db.SaveChanges()).Entries.Single();
            entry.OriginalValues.SetValues(entry.GetDatabaseValues()!);
            Assert.Equal(1, db.SaveChanges());

            thirdPost.Title = "third";
            Assert.Throws<DbUpdateConcurrencyException>(() => third.SaveChanges());
            Assert.Equal("mine/body", posts.Stored());
        }
    }
}
