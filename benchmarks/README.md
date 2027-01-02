# Benchmarks

`MongoDB.EntityFrameworkCore.Benchmarks` compares EF with code written by hand for the same query (`ByHand.cs`), on the driver that the provider
is built on. Set `MONGODB_URI`, or have a replica set on `localhost:27017`.

```bash
cd benchmarks/MongoDB.EntityFrameworkCore.Benchmarks
dotnet run -c "Release EF10" -- --check                      # compares the data of both and runs every benchmark once; measures nothing
dotnet run -c "Release EF10" -- --shapes --filter '*Native*'  # also --single, --extended, or none of them for the headline benchmarks
```

## Reading the results

- **`HandWritten` is not a lower bound.** It reads each row into a `BsonDocument` and builds the object from that, as application code without EF would.
  EF reads the rows in another way, so it can be faster or allocate less. A lower number for EF is not a mistake in the benchmark.
- Results named `DriverOnly` are older. They used the driver's LINQ and typed collections, and can't be compared with `HandWritten`.
- The hand-written code doesn't track. A tracked EF query has the same hand-written twin as the untracked one, so its difference includes the tracking.

## Comparing with the official driver

`compare-with-official-driver.py` runs the same query shapes on the official `MongoDB.Driver` (`MongoDB.Driver.Benchmarks`), by hand on Whippet, and with EF.
The official driver has a program of its own, because both drivers have an assembly named `MongoDB.Bson`. For the same reason it is not in the
solution, and each of the two programs refuses to build into a folder that holds the other driver.

```bash
dotnet build benchmarks/MongoDB.EntityFrameworkCore.Benchmarks -c "Release EF10"
dotnet build benchmarks/MongoDB.Driver.Benchmarks -c Release
python benchmarks/compare-with-official-driver.py
```

- A shape is measured only if all three return the same data. If they don't, it is refused, and the script ends with exit code 1.
- The bytes can be used from any run. Times are shown only if the machine was quiet enough (`--max-load`).
- A few shapes measure the official driver twice, as a control. A time difference no larger than the control's is noise.
- The driver never tracks. A shape whose name ends with `Tracked` compares a tracked EF query with it, so its difference includes the tracking.
- To add a shape, write it in `MongoDB.Driver.Benchmarks/Program.cs` with the name and the result type that it has in `QueryShapeBenchmarks`.
- **Results are not committed**, and don't belong in issues or pull requests. They go to `official-results/`, which git ignores.
