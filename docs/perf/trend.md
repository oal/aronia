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
| 2026-12-17 `8f7c29f9` Before #183 | 3.0 s | 774 ms | 512 MB | 1 524 | 13.5 ms | 27.1 ms | 299 ms | 17.9 ms | 714 ms | 70.1 MB | 368 MB | 320 MB |
| 2026-12-17 `e83548da` Referenced entries as stubs show them (#183) | 3.3 s | 541 ms | 320 MB | 1 356 | 16.3 ms | 31.6 ms | 429 ms | 15.0 ms | 886 ms | 72.5 MB | 293 MB | 275 MB |
| 2026-12-18 `26cebe33` Search snippets, before | 6.9 s | 771 ms | 188 MB | 78.6 | – | – | – | – | 1 959 ms | 73.9 MB | 190 MB | 168 MB |
| 2026-12-18 `e060e752` Search snippets, after | 8.0 s | 643 ms | 186 MB | 77.0 | – | – | – | – | 2 077 ms | 73.4 MB | 177 MB | 170 MB |
| 2026-12-22 `651945c1` Document head, before | 5.4 s | 875 ms | 187 MB | 78.8 | 52.3 ms | 88.5 ms | 1 092 ms | 33.4 ms | 1 799 ms | 75.7 MB | 206 MB | 194 MB |
| 2026-12-22 `cecb775a` Search text, before | 6.9 s | 783 ms | 188 MB | 76.0 | – | – | – | – | 2 007 ms | 75.6 MB | 188 MB | 171 MB |
| 2026-12-22 `d85aed73` Search text, after | 5.9 s | 651 ms | 187 MB | 74.2 | – | – | – | – | 1 843 ms | 75.6 MB | 186 MB | 175 MB |

## small, the small site, AMD Ryzen 9 9950X 16-Core Processor, 32 threads, 123 GB

| Run | First seed | Unchanged seed | Allocated | Statements | Autosave | Publish | Publish 50 | A page | Start | Empty | At most | After the work |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 2026-12-17 `0363b709` Baseline | 2.3 s | 1 014 ms | 511 MB | – | 20.7 ms | 24.8 ms | 368 ms | 16.8 ms | 665 ms | 56.5 MB | 274 MB | 221 MB |
| 2026-12-17 `8f7c29f9` Before #183 (1 of 3 rounds failed) | 2.5 s | 1 093 ms | 512 MB | – | 16.6 ms | 17.1 ms | 384 ms | 12.3 ms | 880 ms | 57.9 MB | 322 MB | 247 MB |
| 2026-12-17 `e83548da` Referenced entries as stubs show them (#183) | 2.2 s | 557 ms | 320 MB | – | 17.3 ms | 18.5 ms | 392 ms | 5.26 ms | 711 ms | 58.2 MB | 246 MB | 222 MB |
| 2026-12-22 `651945c1` Document head, before | 5.9 s | 1 366 ms | 188 MB | – | 36.3 ms | 47.7 ms | 869 ms | 14.3 ms | 1 456 ms | 60.9 MB | 227 MB | 205 MB |
| 2026-12-22 `cecb775a` Search text, before | 5.2 s | 1 062 ms | 188 MB | – | – | – | – | – | 1 105 ms | 62.0 MB | 176 MB | 169 MB |
| 2026-12-22 `d85aed73` Search text, after | 4.6 s | 753 ms | 188 MB | – | – | – | – | – | 1 132 ms | 60.5 MB | 174 MB | 166 MB |

## tiny, the small site, AMD Ryzen 9 9950X 16-Core Processor, 32 threads, 123 GB

| Run | First seed | Unchanged seed | Allocated | Statements | Autosave | Publish | Publish 50 | A page | Start | Empty | At most | After the work |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 2026-12-17 `0363b709` Baseline (2 of 3 rounds failed) | 2.4 s | 1 019 ms | 512 MB | – | 15.4 ms | 17.9 ms | 341 ms | 10.8 ms | 648 ms | 57.8 MB | 244 MB | 201 MB |
| 2026-12-17 `8f7c29f9` Before #183 (2 of 3 rounds failed) | 2.4 s | 1 062 ms | 513 MB | – | 20.4 ms | 26.8 ms | 506 ms | 21.8 ms | 1 427 ms | 58.0 MB | 242 MB | 199 MB |
| 2026-12-17 `e83548da` Referenced entries as stubs show them (#183) | 2.7 s | 613 ms | 320 MB | – | 19.5 ms | 22.5 ms | 557 ms | 8.11 ms | 834 ms | 58.0 MB | 217 MB | 212 MB |

## small, 5000 more pages, AMD Ryzen 9 9950X 16-Core Processor, 32 threads, 123 GB

| Run | First seed | Unchanged seed | Allocated | Statements | Autosave | Publish | Publish 50 | A page | Start | Empty | At most | After the work |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 2026-12-17 `0363b709` Baseline | 2.3 s | 852 ms | 517 MB | – | 12.4 ms | 14.1 ms | 55.0 ms | 7.19 ms | 700 ms | 57.9 MB | 265 MB | 231 MB |
