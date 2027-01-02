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
