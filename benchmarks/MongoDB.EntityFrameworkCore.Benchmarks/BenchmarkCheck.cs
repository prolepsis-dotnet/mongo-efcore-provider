using System.Reflection;
using BenchmarkDotNet.Attributes;

namespace MongoDB.EntityFrameworkCore.Benchmarks;

// --check [class name]: sets up each benchmark class once, which compares the data of the hand-written code with that of EF, and then runs every
// benchmark of it once. It shows that they work, and measures nothing. BenchmarkDotNet would seed the database again for every benchmark.
internal static class BenchmarkCheck
{
    private static readonly Type[] Classes =
        [typeof(HeadlineBenchmarks), typeof(SingleResultBenchmarks), typeof(ExtendedBenchmarks), typeof(QueryShapeBenchmarks)];

    public static int Run(string[] args)
    {
        var name = args.SkipWhile(a => a != "--check").Skip(1).FirstOrDefault();
        var classes = Classes.Where(c => name is null || c.Name == name).ToArray();
        if (classes.Length == 0)
            throw new ArgumentException($"unknown class {name}; use one of {string.Join(", ", Classes.Select(c => c.Name))}");

        var failures = 0;
        foreach (var type in classes)
        {
            var instance = Activator.CreateInstance(type)!;
            var ran = 0;
            try
            {
                Call(type, instance, typeof(GlobalSetupAttribute));
                foreach (var method in type.GetMethods().Where(m => m.IsDefined(typeof(BenchmarkAttribute))))
                {
                    var source = method.GetCustomAttribute<ArgumentsSourceAttribute>();
                    var arguments = source is null
                        ? [[]]
                        : ((IEnumerable<object>)type.GetMethod(source.Name)!.Invoke(instance, null)!).Select(a => new[] { a }).ToArray();
                    foreach (var argument in arguments)
                    {
                        try
                        {
                            var result = method.Invoke(instance, argument);
                            (result as Task)?.GetAwaiter().GetResult();
                            ran++;
                        }
                        catch (Exception exception)
                        {
                            failures++;
                            Console.WriteLine($"CHECK {type.Name}.{method.Name}({string.Join(", ", argument)}) failed: {exception.GetBaseException().Message}");
                        }
                    }
                }
            }
            catch (TargetInvocationException exception)
            {
                failures++;
                Console.WriteLine($"CHECK {type.Name} failed: {exception.GetBaseException().Message}");
            }
            finally
            {
                Call(type, instance, typeof(GlobalCleanupAttribute));
            }

            Console.WriteLine($"CHECK {type.Name}: {ran} benchmarks ran");
        }

        return failures == 0 ? 0 : 1;
    }

    private static void Call(Type type, object instance, Type attribute)
        => type.GetMethods().Single(m => m.IsDefined(attribute)).Invoke(instance, null);
}
