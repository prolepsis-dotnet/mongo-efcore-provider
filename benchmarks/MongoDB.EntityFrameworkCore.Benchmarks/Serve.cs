using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MongoDB.Whippet;

namespace MongoDB.EntityFrameworkCore.Benchmarks;

// --serve <uri> <database>: seeds the database for both programs, and then runs the shapes of QueryShapeBenchmarks when it is asked to (ArmServer).
internal static class Serve
{
    public static int Run(string[] args)
    {
        var i = Array.IndexOf(args, "--serve");
        var client = new MongoClient(args[i + 1]);
        var options = new DbContextOptionsBuilder<BenchmarkDbContext>()
            .UseMongoDB(client, args[i + 2])
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .EnableThreadSafetyChecks(false)
            .Options;

        using (var context = new BenchmarkDbContext(options))
        {
            // The server is a standalone one, which has no transactions.
            context.Database.AutoTransactionBehavior = AutoTransactionBehavior.Never;
            QueryShapeBenchmarks.Seed(context);
        }

        var collections = QueryShapeBenchmarks.Open(client.GetDatabase(args[i + 2]));
        var factory = BenchmarkContexts.Pool(options);
        var arms = new Dictionary<(string Shape, string Arm), Arm>();
        foreach (var shape in QueryShapeBenchmarks.AllShapes)
        {
            arms[(shape.Name, "HandWritten")] = new Arm(() => shape.HandWritten(collections), () => shape.HandWrittenHash(collections));
            arms[(shape.Name, "EF_Native")] = new Arm(
                () =>
                {
                    using var context = factory.CreateDbContext();
                    return shape.Ef(context);
                },
                () =>
                {
                    using var context = factory.CreateDbContext();
                    return shape.EfHash(context);
                });
        }

        return ArmServer.Run(arms, typeof(MongoClient).Assembly);
    }
}
