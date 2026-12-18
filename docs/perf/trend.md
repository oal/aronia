# Everyday work over time

Written by `scripts/perf/perf.sh trend` from the runs in [history](history): don't edit it. What the columns mean is in [actions.md](actions.md).
Times are p50. "Empty", "At most" and "After the work" are the host's memory.

## desktop, the small site, AMD Ryzen 9 9950X 16-Core Processor, 32 threads, 123 GB

| Run | First seed | Unchanged seed | Allocated | Statements | Autosave | Publish | Publish 50 | A page | Start | Empty | At most | After the work |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 2026-12-17 `0363b709` Baseline | 3.0 s | 908 ms | 512 MB | 1 525 | 15.0 ms | 31.1 ms | 326 ms | 19.7 ms | 725 ms | 73.3 MB | 685 MB | 657 MB |

## small-slow, the small site, AMD Ryzen 9 9950X 16-Core Processor, 32 threads, 123 GB

| Run | First seed | Unchanged seed | Allocated | Statements | Autosave | Publish | Publish 50 | A page | Start | Empty | At most | After the work |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 2026-12-17 `0363b709` Baseline | 5.8 s | 2 242 ms | 512 MB | – | 47.5 ms | 29.1 ms | 795 ms | 17.8 ms | 1 401 ms | 56.7 MB | 313 MB | 242 MB |

## vps, the small site, AMD Ryzen 9 9950X 16-Core Processor, 32 threads, 123 GB

| Run | First seed | Unchanged seed | Allocated | Statements | Autosave | Publish | Publish 50 | A page | Start | Empty | At most | After the work |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 2026-12-17 `0363b709` Baseline | 3.5 s | 918 ms | 511 MB | 1 526 | 19.8 ms | 37.0 ms | 410 ms | 26.1 ms | 951 ms | 71.3 MB | 368 MB | 299 MB |

## small, the small site, AMD Ryzen 9 9950X 16-Core Processor, 32 threads, 123 GB

| Run | First seed | Unchanged seed | Allocated | Statements | Autosave | Publish | Publish 50 | A page | Start | Empty | At most | After the work |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 2026-12-17 `0363b709` Baseline | 2.3 s | 1 014 ms | 511 MB | – | 20.7 ms | 24.8 ms | 368 ms | 16.8 ms | 665 ms | 56.5 MB | 274 MB | 221 MB |

## tiny, the small site, AMD Ryzen 9 9950X 16-Core Processor, 32 threads, 123 GB

| Run | First seed | Unchanged seed | Allocated | Statements | Autosave | Publish | Publish 50 | A page | Start | Empty | At most | After the work |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 2026-12-17 `0363b709` Baseline (2 of 3 rounds failed) | 2.4 s | 1 019 ms | 512 MB | – | 15.4 ms | 17.9 ms | 341 ms | 10.8 ms | 648 ms | 57.8 MB | 244 MB | 201 MB |

## small, 5000 more pages, AMD Ryzen 9 9950X 16-Core Processor, 32 threads, 123 GB

| Run | First seed | Unchanged seed | Allocated | Statements | Autosave | Publish | Publish 50 | A page | Start | Empty | At most | After the work |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 2026-12-17 `0363b709` Baseline | 2.3 s | 852 ms | 517 MB | – | 12.4 ms | 14.1 ms | 55.0 ms | 7.19 ms | 700 ms | 57.9 MB | 265 MB | 231 MB |
