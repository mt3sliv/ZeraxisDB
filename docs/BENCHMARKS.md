# Embedded SQL and resolver benchmark

At 256 revisions per row the ordinary writer reopened in a median 45.86 ms. The checkpoint writer applied 7,168 inputs instead of 9,216 but reopened in 46.96 ms. After the correction workload it used 377,861 bytes versus 249,136. This run did not demonstrate a median reopen benefit. Persisted prefixes remain opt-in.

Both modes cache immutable prefixes for historical reads. With ordinary writes, median ReadAt was 1.70 µs at depth 256 and full Replay took 66.60 µs. SQL over the same eight current rows had median 21.00 µs at both depths and recorded zero additional resolver folds.

## Reproduction

Run from the repo root in a fresh PowerShell process. The benchmark is an independent console project with no added packages.

```powershell
dotnet build benchmarks/Zeraxis.Benchmarks -c Release
$env:DOTNET_TieredCompilation='0'
dotnet benchmarks/Zeraxis.Benchmarks/bin/Release/net10.0/Zeraxis.Benchmarks.dll
```

AMD Ryzen 7 7730U, 16 logical processors, Windows build 26300 x64, .NET 10.0.0. Single writer in an isolated local temp directory. Default 16 KiB pages and 65,536-row groups. Standard write-through commits flush pack and decision. No cache eviction. Device model and cache behavior were not characterized.

Each case starts with eight rows and one SUM column. Each append adds 1 to all eight rows. The first eight appends warm the writer. Each open validates the first row. One warm open precedes 12 measurements. After 20 warmups, SQL executes SELECT SUM(V) FROM T 500 times. Prefix and full reads each target the penultimate revision of one row 1,000 times. Each correction workload warms once then performs 20 staged and approved middle-revision replacements targeting one or all eight rows. The program checks historical results against full replay before and after corrections.

Timings use Stopwatch per operation, nearest-rank percentiles and reciprocal mean latency for throughput. Allocations count managed bytes on the calling thread. Storage includes pack, indexes and log. Amplification is file growth over 64 bytes of Int64 input per measured append. Final bytes and process working set are sampled after corrections. Loaded and applied counters describe the last reopen before corrections. Sample sizes are small, particularly for tail latencies. Results are machine-specific and are not regression thresholds.

## Recorded Release run

```text
operation samples ops/s p50_us p95_us p99_us bytes/op
depth=32 persist=False
append 24 334 2979.10 3612.00 3633.30 38856
storage=30491 amplification=12.34
open 12 133 6682.10 11164.50 11164.50 1134816
sql 500 42278 21.00 34.60 100.40 12984
prefix 1000 229142 1.20 2.20 4.00 440
full 1000 128819 7.20 9.50 14.60 4080
correct1 20 176 5114.50 6326.20 12366.20 28497
correct8 20 180 5672.40 5978.80 6787.50 49748
loaded=0 applied=1152 finalBytes=72176 workingSet=57077760
depth=32 persist=True
append 24 302 3029.90 5417.30 5831.00 40942
storage=34651 amplification=14.38
open 12 128 6843.50 16555.60 16555.60 1171585
sql 500 36897 21.20 37.30 57.30 12984
prefix 1000 634156 1.20 2.60 3.90 440
full 1000 111692 7.20 8.60 14.20 4080
correct1 20 171 5565.20 7853.20 8636.20 29672
correct8 20 129 8002.40 8815.20 8944.00 62388
loaded=32 applied=896 finalBytes=105631 workingSet=57745408
depth=256 persist=False
append 248 316 2975.70 4132.40 7890.70 45556
storage=207451 amplification=12.34
open 12 21 45856.30 59534.00 59534.00 9558417
sql 500 19290 21.00 54.20 91.70 12984
prefix 1000 546388 1.70 2.80 3.80 584
full 1000 12039 66.60 129.70 233.50 36096
correct1 20 190 5159.60 6555.20 7148.20 44664
correct8 20 168 5838.90 6912.80 7714.30 132816
loaded=0 applied=9216 finalBytes=249136 workingSet=61005824
depth=256 persist=True
append 248 286 3176.10 5529.50 6742.10 47354
storage=240731 amplification=14.38
open 12 21 46963.80 56967.50 56967.50 9758805
sql 500 21526 20.70 38.80 52.60 12984
prefix 1000 330458 2.90 3.90 5.30 584
full 1000 10660 89.00 136.40 212.90 36096
correct1 20 172 5653.00 6712.00 7311.40 48376
correct8 20 123 8076.90 9469.20 10618.60 161008
loaded=256 applied=7168 finalBytes=377861 workingSet=55226368
```

## Phase 6 relationship workload

Build the benchmark project in Release and run its DLL with --relations and DOTNET_TieredCompilation=0. Windows 10.0.26300 x64, .NET 10.0.0, 16 logical processors. The default durable writer holds 16 parents and 128 children in a temporary directory. One warmup publication precedes each 24-sample series. Each edit assigns an eight-byte amount to one or all 128 rows. All 16 parent results were checked against full evaluation before timing full graph recomputation and a single materialized read.

| Operation | Samples | ops/s | p50 µs | p95 µs | p99 µs | allocated bytes/op |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Publish 1, refresh 1 group | 24 | 120 | 7828.10 | 12376.20 | 12521.40 | 322975 |
| Full graph after sparse writes | 24 | 845 | 994.10 | 1564.70 | 4510.30 | 149096 |
| Read after sparse writes | 10000 | 1362491 | 0.60 | 0.70 | 1.80 | 96 |
| Publish 128, refresh 16 groups | 24 | 114 | 7844.60 | 18523.90 | 19428.00 | 720576 |
| Full graph after dense writes | 24 | 911 | 1078.30 | 1402.50 | 1471.20 | 149096 |
| Read after dense writes | 10000 | 1460686 | 0.60 | 0.70 | 7.10 | 96 |

Total files including indexes grew to 958,340 and then 1,259,815 bytes. File growth divided by measured payload was 683.75× and 11.78× respectively. Process working sets were 55,046,144 and 58,818,560 bytes. Allocation counts are for the calling thread. Full evaluation excludes commit I/O. Publication includes validation, index reconstruction and durable writes. These timings cannot isolate the speedup from incremental calculation. The sparse case highlights the cost of writing the entire relationship root.
