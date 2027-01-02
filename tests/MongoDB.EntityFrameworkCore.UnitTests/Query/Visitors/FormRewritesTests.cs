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


using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using MongoDB.EntityFrameworkCore.Query.NativeTranslation;
using MongoDB.EntityFrameworkCore.Query.Visitors;

namespace MongoDB.EntityFrameworkCore.UnitTests.Query.Visitors;

public class FormRewritesTests
{
    public static TheoryData<string> Forms
        => new(Conditions.Keys);

    public static TheoryData<string> FormsAfterExpansion
        => new(FormRewrites.All.Where(e => e.AfterExpansion).Select(e => e.Name));

    // One for each rewrite. The name says which.
    private static readonly Dictionary<string, Expression<Func<Animal, bool>>> Conditions = new()
    {
#if EF8 || EF9
        { nameof(LambdaParameterRenamer), __a => __a.Name != null },
#endif
        { nameof(InterfaceMemberRewriter), a => ((IAnimal)a).Name == "Rex" },
        { nameof(EqualsNullRewriter), a => Equals(a.Name, null) },
        { nameof(EntityFrameworkDetourExpressionVisitor), a => a.Toys == null },
        { nameof(NullableConversionRewriter), a => (bool)a.Tame! },
        { nameof(NamedPropertyTextRewriter), a => "r" + EF.Property<object>(a, "Rank") == "r2" },
        { nameof(ByteArrayLengthRewriter), a => a.Photo.Any() },
        { nameof(DowncastEqualityRewriter), a => a as Dog == new Dog { Id = 1 } }
    };

    [Fact]
    public void Each_rewrite_has_a_condition_here()
        => Assert.Equal(FormRewrites.All.Select(e => e.Name).Order(), Conditions.Keys.Order());

    [Fact]
    public void Each_rewrite_comes_after_those_that_it_names()
    {
        for (var i = 0; i < FormRewrites.All.Count; i++)
        {
            var earlier = FormRewrites.All.Take(i).Select(e => e.Name).ToList();
            Assert.All(FormRewrites.All[i].After, name => Assert.Contains(name, earlier));
        }
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public void A_form_is_replaced_and_the_second_time_nothing_changes(string name)
    {
        var rewrites = Create();

        var once = rewrites.ApplyAtStart(Conditions[name]);

        Assert.NotSame(Conditions[name], once);
        Assert.Same(once, rewrites.ApplyBeforeExpansion(once));
        Assert.Same(once, rewrites.ApplyAfterExpansion(once));
        rewrites.CheckNothingIsLeft(once);
    }

    // EF Core gives a filter to NormalizeQueryableMethod, and the query has it after navigation expansion.
    [Fact]
    public void Each_rewrite_sees_the_query_filters()
        => Assert.All(FormRewrites.All, entry => Assert.True(entry.BeforeExpansion || entry.AfterExpansion, entry.Name));

    [Theory]
    [MemberData(nameof(FormsAfterExpansion))]
    public void A_form_that_is_left_is_found(string name)
    {
        var rewrites = Create();

        var exception = Assert.Throws<QueryCheckFailedException>(() => rewrites.CheckNothingIsLeft(Conditions[name]));

        Assert.Contains(name, exception.Message);
    }

    [Fact]
    public void A_null_test_of_a_collection_is_kept_in_any_spelling()
    {
        var rewrites = Create();
        Expression<Func<Animal, bool>> condition = a => Equals(((IAnimal)a).Toys, null);

        var body = ((LambdaExpression)rewrites.ApplyBeforeExpansion(condition)).Body;

        // A cast to the type that it has already, which navigation expansion doesn't look through.
        var kept = Assert.IsAssignableFrom<UnaryExpression>(Assert.IsAssignableFrom<BinaryExpression>(body).Left);
        Assert.Equal(kept.Type, kept.Operand.Type);
        Assert.Equal(typeof(Animal), Assert.IsAssignableFrom<MemberExpression>(kept.Operand).Expression!.Type);
    }

    private static FormRewrites Create()
    {
        using var db = SingleEntityDbContext.Create<Animal>(mb =>
        {
            mb.Entity<Animal>().OwnsMany(a => a.Toys);
            mb.Entity<Dog>();
        });
        return new FormRewrites(db.GetService<IQueryCompilationContextFactory>().Create(async: false));
    }

    private interface IAnimal
    {
        string? Name { get; }
        List<Toy>? Toys { get; }
    }

    private class Animal : IAnimal
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public bool? Tame { get; set; }
        public int Rank { get; set; }
        public byte[] Photo { get; set; } = [];
        public List<Toy>? Toys { get; set; }
    }

    private class Dog : Animal;

    private class Toy
    {
        public int N { get; set; }
    }
}
