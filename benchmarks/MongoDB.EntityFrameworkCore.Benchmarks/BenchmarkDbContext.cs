using Microsoft.EntityFrameworkCore;

namespace MongoDB.EntityFrameworkCore.Benchmarks;

public class BenchmarkDbContext : DbContext
{
    public BenchmarkDbContext(DbContextOptions options) : base(options)
    {
    }

    public DbSet<FlatItem> FlatItems => Set<FlatItem>();
    public DbSet<Review> Reviews => Set<Review>();
    public DbSet<Product> Products => Set<Product>();
    public DbSet<Account> Accounts => Set<Account>();
    public DbSet<Order> Orders => Set<Order>();
    public DbSet<WideEntity> Wides => Set<WideEntity>();
    public DbSet<MediumEntity> Mediums => Set<MediumEntity>();
    public DbSet<Category> Categories => Set<Category>();
    public DbSet<Author> Authors => Set<Author>();
    public DbSet<Article> Articles => Set<Article>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<FlatItem>();
        modelBuilder.Entity<Review>().HasOne(r => r.Product).WithMany().HasForeignKey(r => r.ProductId);

        modelBuilder.Entity<Category>();
        modelBuilder.Entity<Author>();
        modelBuilder.Entity<Article>(b =>
        {
            b.HasOne(a => a.Category).WithMany(c => c.Articles).HasForeignKey(a => a.CategoryId);
            b.HasOne(a => a.Author).WithMany().HasForeignKey(a => a.AuthorId);
        });

        modelBuilder.Entity<Account>();
        modelBuilder.Entity<WideEntity>();
        modelBuilder.Entity<MediumEntity>();
        modelBuilder.Entity<Order>(b =>
        {
            b.HasOne(o => o.Account).WithMany().HasForeignKey(o => o.AccountId);
            b.OwnsOne(o => o.Shipping, s => s.OwnsOne(si => si.Address));
            b.OwnsMany(o => o.Lines, l =>
            {
                l.OwnsOne(li => li.Meta);
                l.OwnsMany(li => li.Discounts);
            });
        });
    }
}
