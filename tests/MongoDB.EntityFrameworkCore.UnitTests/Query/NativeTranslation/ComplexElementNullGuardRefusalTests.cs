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
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;
using MongoDB.EntityFrameworkCore.Infrastructure;
using MongoDB.EntityFrameworkCore.Query.Expressions;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;

namespace MongoDB.EntityFrameworkCore.UnitTests.Query.NativeTranslation;

/// <summary>
/// Which reads of a COMPLEX collection's elements a bulk operation may make (<see cref="ComplexElementNullGuardRefusal.FindForBulk"/>), and which are
/// refused because their answer over a null element isn't known to be a query's. Owned elements and root predicates are not concerned.
/// </summary>
public class ComplexElementNullGuardRefusalTests
{
    public class Stop
    {
        public string City { get; set; } = null!;
        public string? Note { get; set; }
        public int Floor { get; set; }
        public int? Zip { get; set; }
        public bool Verified { get; set; }
        public DateTime When { get; set; }
        public DateTimeOffset Stamp { get; set; }
        public List<int> Nums { get; set; } = [];
    }

    public class Route
    {
        public int Id { get; set; }
        public string Name { get; set; } = null!;
        public DateTime Departs { get; set; }
        public List<Stop> Stops { get; set; } = [];
        public List<Stop> Owned { get; set; } = [];
    }

    private static readonly IModel Model = BuildModel();

    private static IModel BuildModel()
    {
        using var db = new RouteContext();
        return db.Model;
    }

    private static Expression Query(Expression<Func<IQueryable<Route>, IQueryable<Route>>> query) => query.Body;

    private static Expression Scalar<T>(Expression<Func<IQueryable<Route>, T>> query) => query.Body;

    [Theory]
    [MemberData(nameof(BulkAllowedShapes))]
    public void Bulk_allow_list_admits_the_allowed_shapes(string label, Expression captured)
        => Assert.True(ComplexElementNullGuardRefusal.FindForBulk([captured], Model) is null, label);

    public static IEnumerable<object[]> BulkAllowedShapes()
    {
        yield return ["== constant", Query(q => q.Where(r => r.Stops.Any(s => s.City == "Oslo")))];
        yield return ["!= constant, constant on the left", Query(q => q.Where(r => r.Stops.Any(s => "Oslo" != s.City)))];
        yield return ["nullable == non-null constant", Query(q => q.Where(r => r.Stops.Any(s => s.Zip == 5)))];
        yield return ["bool == true", Query(q => q.Where(r => r.Stops.Any(s => s.Verified == true)))];
        yield return ["bare bool and its negation under && / ||", Query(q => q.Where(r => r.Stops.Any(s => s.Verified && !(s.Verified || s.City == "X"))))];
        yield return ["non-nullable list Contains", Query(q => q.Where(r => r.Stops.Any(s => new[] { 1, 2 }.Contains(s.Floor))))];
        yield return ["nullable list without null Contains", Query(q => q.Where(r => r.Stops.Any(s => new int?[] { 1, 2 }.Contains(s.Zip))))];
        yield return ["All", Query(q => q.Where(r => r.Stops.All(s => s.City == "Oslo")))];
        yield return ["Count(pred) compared", Query(q => q.Where(r => r.Stops.Count(s => s.City == "Oslo") > 1))];
        yield return ["Where(pred).Skip(1).Any()", Query(q => q.Where(r => r.Stops.Where(s => s.City == "Oslo").Skip(1).Any()))];
        yield return ["bare Any / Count / LongCount", Query(q => q.Where(r => r.Stops.Any() && r.Stops.Count > 0 && r.Stops.LongCount() > 0))];
        yield return ["root predicate only", Query(q => q.Where(r => r.Departs < DateTime.UnixEpoch && r.Name == "x"))];
        yield return ["owned collection relational (owned scopes untouched)", Query(q => q.Where(r => r.Owned.Any(s => s.Floor < 1)))];
    }

    [Theory]
    [MemberData(nameof(BulkRefusedShapes))]
    public void Bulk_allow_list_refuses_everything_else(string label, Expression captured, string shape)
    {
        var found = ComplexElementNullGuardRefusal.FindForBulk([captured], Model);
        Assert.True(found is not null, label);
        Assert.Contains(shape, found!.Value.Shape);
    }

    public static IEnumerable<object[]> BulkRefusedShapes()
    {
        yield return ["relational", Query(q => q.Where(r => r.Stops.Any(s => s.Floor > 1))), "the element predicate"];
        yield return ["== null", Query(q => q.Where(r => r.Stops.Any(s => s.Note == null))), "the element predicate"];
        yield return ["HasValue", Query(q => q.Where(r => r.Stops.Any(s => s.Zip.HasValue))), "the element predicate"];
        yield return ["bool == false", Query(q => q.Where(r => r.Stops.Any(s => s.Verified == false))), "the element predicate"];
        yield return ["bool != false (a null element reads false; the driver's $ne is true)", Query(q => q.Where(r => r.Stops.Any(s => s.Verified != false))), "the element predicate"];
        yield return ["list with null", Query(q => q.Where(r => r.Stops.Any(s => new int?[] { null }.Contains(s.Zip)))), "the element predicate"];
        yield return ["member vs member", Query(q => q.Where(r => r.Stops.Any(s => s.City == s.Note))), "the element predicate"];
        yield return ["member vs root member", Query(q => q.Where(r => r.Stops.Any(s => s.City == r.Name))), "the element predicate"];
        yield return ["string method", Query(q => q.Where(r => r.Stops.Any(s => s.City.StartsWith("O")))), "the element predicate"];
        yield return ["arithmetic in equality", Query(q => q.Where(r => r.Stops.Any(s => s.Floor + 1 == 2))), "the element predicate"];
        yield return ["Select", Query(q => q.Where(r => r.Stops.Select(s => s.Floor).Contains(1))), "the operator 'Select'"];
        yield return ["Max", Query(q => q.Where(r => r.Stops.Max(s => s.Floor) > 1)), "the operator 'Max'"];
        yield return ["OrderBy", Query(q => q.Where(r => r.Stops.OrderBy(s => s.Floor).Any())), "the operator 'OrderBy'"];
        yield return ["collection read outside an operator", Query(q => q.Where(r => r.Stops != null)), "a read of the collection"];
        // The EF.Property spelling of the same read reaches the method-call arm, not the member arm (without this
        // row the method-call arm's check survived mutation).
        yield return ["EF.Property collection read outside an operator",
            Query(q => q.Where(r => EF.Property<List<Stop>>(r, nameof(Route.Stops)) != null)), "a read of the collection"];
        // A lambda over complex elements the keying cannot bind (its source unknown, e.g. reached through a navigation) is
        // refused rather than trusted.
        yield return ["unbound element lambda", Scalar(q => (Expression<Func<Stop, bool>>)(s => s.Floor < 1)), "cannot bind to its collection"];
    }

    // ── Fix round 1: collection CLR types (I1) and unknown extension nodes ─────────────────────────────────────────

    public class Tag
    {
        public string Label { get; set; } = null!;
    }

    public class ArrayHolder { public int Id { get; set; } public Tag[] Items { get; set; } = []; }
    public class ListHolder { public int Id { get; set; } public List<Tag> Items { get; set; } = []; }
    public class IListHolder { public int Id { get; set; } public IList<Tag> Items { get; set; } = []; }
    public class ObservableHolder { public int Id { get; set; } public System.Collections.ObjectModel.ObservableCollection<Tag> Items { get; set; } = []; }
    public class TagList : List<Tag>;
    public class SubclassHolder { public int Id { get; set; } public TagList Items { get; set; } = []; }

    private sealed class HolderContext<T>(Action<ModelBuilder> configure) : DbContext where T : class
    {
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
            => optionsBuilder
                .UseMongoDB("mongodb://localhost:27017", "UnitTests")
                .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, PerInstanceModelCacheKeyFactory>()
                .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));

        protected override void OnModelCreating(ModelBuilder modelBuilder) => configure(modelBuilder);
    }

    private sealed class PerInstanceModelCacheKeyFactory : Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) => (context.GetType(), designTime);
    }

    private static IModel HolderModel<T>(Action<ModelBuilder> configure) where T : class
    {
        using var db = new HolderContext<T>(configure);
        return db.Model;
    }

    [Fact]
    public void Bulk_refuses_operators_over_other_collection_types()
    {
        // Admitted (a List<T> is assignable): List<T>, IList<T> (and IEnumerable<T>/ICollection<T>/
        // IReadOnlyList<T>, which EF10 rejects for complex collections at model/serializer level: measured). Refused:
        // ObservableCollection<T>, Collection<T>, a List<T> subclass (any concrete type a List<T> doesn't fit). T[] is
        // refused too (the provider reads one, but EF cannot snapshot it, so no List<T> fits).
        Assert.Null(ComplexElementNullGuardRefusal.FindForBulk(
            [(Expression<Func<IQueryable<ListHolder>, IQueryable<ListHolder>>>)(q => q.Where(h => h.Items.Any(i => i.Label == "l")))],
            HolderModel<ListHolder>(mb => mb.Entity<ListHolder>().ComplexCollection(h => h.Items))));
        Assert.Null(ComplexElementNullGuardRefusal.FindForBulk(
            [(Expression<Func<IQueryable<IListHolder>, IQueryable<IListHolder>>>)(q => q.Where(h => h.Items.Any(i => i.Label == "l")))],
            HolderModel<IListHolder>(mb => mb.Entity<IListHolder>().ComplexCollection(h => h.Items))));

        var array = ComplexElementNullGuardRefusal.FindForBulk(
            [(Expression<Func<IQueryable<ArrayHolder>, IQueryable<ArrayHolder>>>)(q => q.Where(h => h.Items.Any(i => i.Label == "l")))],
            HolderModel<ArrayHolder>(mb => mb.Entity<ArrayHolder>().ComplexCollection(h => h.Items)));
        Assert.Contains("whose CLR type cannot hold a List<T>", array!.Value.Shape);

        var subclass = ComplexElementNullGuardRefusal.FindForBulk(
            [(Expression<Func<IQueryable<SubclassHolder>, IQueryable<SubclassHolder>>>)(q => q.Where(h => h.Items.Any(i => i.Label == "l")))],
            HolderModel<SubclassHolder>(mb => mb.Entity<SubclassHolder>().ComplexCollection(h => h.Items)));
        Assert.Contains("whose CLR type cannot hold a List<T>", subclass!.Value.Shape);

        var observable = ComplexElementNullGuardRefusal.FindForBulk(
            [(Expression<Func<IQueryable<ObservableHolder>, IQueryable<ObservableHolder>>>)(q => q.Where(h => h.Items.Any(i => i.Label == "l")))],
            HolderModel<ObservableHolder>(mb => mb.Entity<ObservableHolder>().ComplexCollection(h => h.Items)));
        Assert.Contains("whose CLR type cannot hold a List<T>", observable!.Value.Shape);
    }

    [Theory]
    [InlineData(typeof(List<Tag>), true)]
    [InlineData(typeof(IList<Tag>), true)]
    [InlineData(typeof(ICollection<Tag>), true)]
    [InlineData(typeof(IEnumerable<Tag>), true)]
    [InlineData(typeof(IReadOnlyList<Tag>), true)]
    [InlineData(typeof(IReadOnlyCollection<Tag>), true)]
    [InlineData(typeof(Tag[]), false)]
    [InlineData(typeof(HashSet<Tag>), false)]
    [InlineData(typeof(System.Collections.ObjectModel.ObservableCollection<Tag>), false)]
    [InlineData(typeof(System.Collections.ObjectModel.Collection<Tag>), false)]
    public void The_shared_normalisation_predicate_per_collection_type(Type type, bool normalised)
        => Assert.Equal(normalised, type.IsNormalizableToEmptyList(out _));

    private sealed class OpaqueExtension(Expression inner) : Expression
    {
        public Expression Inner { get; } = inner;

        public override ExpressionType NodeType => ExpressionType.Extension;

        public override Type Type => Inner.Type;
    }

    [Fact]
    public void Bulk_refuses_an_unknown_extension_node_that_could_hide_an_element_lambda()
    {
        Expression<Func<Route, bool>> elementLambdaHolder = r => r.Stops.Any(s => s.Floor < 1);
        var hidden = Expression.Lambda<Func<Route, bool>>(new OpaqueExtension(elementLambdaHolder.Body), elementLambdaHolder.Parameters);
        var captured = Query(q => q.Where(r => true));
        var wrapped = Expression.Call(((MethodCallExpression)captured).Method, ((MethodCallExpression)captured).Arguments[0], Expression.Quote(hidden));
        var found = ComplexElementNullGuardRefusal.FindForBulk([wrapped], Model);
        Assert.Contains("of type 'OpaqueExtension' the bulk check cannot inspect", found!.Value.Shape);
    }

    private sealed class RouteContext : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
            => optionsBuilder
                .UseMongoDB("mongodb://localhost:27017", "UnitTests")
                .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Route>(b =>
            {
                b.ComplexCollection(r => r.Stops);
                b.OwnsMany(r => r.Owned);
            });
    }
}
#endif
