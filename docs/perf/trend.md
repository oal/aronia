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
| 2026-12-22 `cecb775a` Document head, after | 3.9 s | 435 ms | 187 MB | 72.4 | 19.8 ms | 34.4 ms | 481 ms | 12.9 ms | 861 ms | 74.2 MB | 213 MB | 195 MB |
| 2026-12-22 `651945c1` Document head, before | 3.7 s | 674 ms | 188 MB | 74.0 | 26.7 ms | 37.0 ms | 489 ms | 17.3 ms | 882 ms | 75.1 MB | 217 MB | 199 MB |
| 2026-12-22 `1ca7400f` Search text, main | 4.7 s | 647 ms | 188 MB | 76.0 | – | – | – | – | 1 176 ms | 75.4 MB | 186 MB | 174 MB |
| 2026-12-22 `5ef5159d` Search text, after | 3.7 s | 499 ms | 189 MB | 71.4 | – | – | – | – | 910 ms | 71.7 MB | 176 MB | 172 MB |
| 2026-12-22 `abb47f80` Search text, before | 4.6 s | 474 ms | 189 MB | 69.0 | – | – | – | – | 956 ms | 73.2 MB | 181 MB | 175 MB |
| 2026-12-22 `d580403c` Snippet words, before | 5.9 s | 710 ms | 187 MB | 75.0 | – | – | – | – | 1 159 ms | 75.1 MB | 183 MB | 174 MB |
| 2026-12-22 `89572772` Snippet words, after | 4.2 s | 517 ms | 187 MB | 73.2 | – | – | – | – | 921 ms | 75.3 MB | 178 MB | 173 MB |
| 2026-12-22 `b3efe5af` Independent reads one by one | 3.7 s | 559 ms | 188 MB | 72.8 | 25.7 ms | 44.4 ms | 598 ms | 23.8 ms | 1 096 ms | 75.8 MB | 215 MB | 201 MB |
| 2026-12-22 `91106c63` Independent reads together (#354) | 5.6 s | 598 ms | 189 MB | 73.6 | 34.3 ms | 55.8 ms | 783 ms | 22.6 ms | 1 062 ms | 73.3 MB | 208 MB | 193 MB |
| 2026-12-22 `b3efe5af` Independent reads one by one | 5.5 s | 695 ms | 189 MB | 77.0 | 46.9 ms | 64.3 ms | 835 ms | 26.7 ms | 1 150 ms | 75.5 MB | 220 MB | 196 MB |
| 2026-12-22 `91106c63` Independent reads together (#354) | 3.8 s | 582 ms | 188 MB | 70.6 | 26.4 ms | 46.8 ms | 594 ms | 17.3 ms | 995 ms | 74.7 MB | 218 MB | 196 MB |
| 2026-12-22 `4353255c` Kept plans, after | 3.1 s | 438 ms | 188 MB | 71.0 | 26.6 ms | 34.5 ms | 391 ms | 7.02 ms | 663 ms | 72.9 MB | 228 MB | 222 MB |
| 2026-12-22 `ec4a44c5` Kept plans, before | 3.3 s | 391 ms | 189 MB | 69.8 | 18.6 ms | 38.9 ms | 451 ms | 11.8 ms | 711 ms | 72.8 MB | 225 MB | 222 MB |
| 2026-12-22 `81351f0c` Kept plans, reads one by one | 2.9 s | 359 ms | 187 MB | 69.0 | 19.8 ms | 35.8 ms | 417 ms | 6.21 ms | 661 ms | 71.5 MB | 231 MB | 207 MB |
| 2026-12-22 `641371e8` Kept plans, reads together (#354) | 3.7 s | 462 ms | 187 MB | 71.0 | 15.3 ms | 29.9 ms | 375 ms | 6.72 ms | 699 ms | 72.3 MB | 226 MB | 222 MB |
| 2026-12-22 `641371e8` Kept plans, reads together (#354) | 4.7 s | 401 ms | 189 MB | 69.0 | 19.5 ms | 38.1 ms | 452 ms | 5.37 ms | 720 ms | 72.6 MB | 229 MB | 216 MB |
| 2026-12-22 `81351f0c` Kept plans, reads one by one | 3.8 s | 445 ms | 188 MB | 72.4 | 26.5 ms | 45.5 ms | 650 ms | 9.96 ms | 702 ms | 72.7 MB | 234 MB | 212 MB |
| 2026-12-30 `e6ec5a07` Allocation batch | 3.1 s | 365 ms | 127 MB | 56.0 | 16.2 ms | 29.9 ms | 268 ms | 2.86 ms | 717 ms | 76.2 MB | 277 MB | 277 MB |
| 2026-12-31 `9c709a9d` SQLite search ranks from bytes | 3.6 s | 444 ms | 127 MB | 59.2 | 18.0 ms | 34.9 ms | 573 ms | 5.47 ms | 886 ms | 77.5 MB | 255 MB | 240 MB |

## small, the small site, AMD Ryzen 9 9950X 16-Core Processor, 32 threads, 123 GB

| Run | First seed | Unchanged seed | Allocated | Statements | Autosave | Publish | Publish 50 | A page | Start | Empty | At most | After the work |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 2026-12-17 `0363b709` Baseline | 2.3 s | 1 014 ms | 511 MB | – | 20.7 ms | 24.8 ms | 368 ms | 16.8 ms | 665 ms | 56.5 MB | 274 MB | 221 MB |
| 2026-12-17 `8f7c29f9` Before #183 (1 of 3 rounds failed) | 2.5 s | 1 093 ms | 512 MB | – | 16.6 ms | 17.1 ms | 384 ms | 12.3 ms | 880 ms | 57.9 MB | 322 MB | 247 MB |
| 2026-12-17 `e83548da` Referenced entries as stubs show them (#183) | 2.2 s | 557 ms | 320 MB | – | 17.3 ms | 18.5 ms | 392 ms | 5.26 ms | 711 ms | 58.2 MB | 246 MB | 222 MB |
| 2026-12-22 `cecb775a` Document head, after | 3.9 s | 615 ms | 188 MB | – | 17.8 ms | 20.9 ms | 537 ms | 6.59 ms | 742 ms | 60.2 MB | 235 MB | 210 MB |
| 2026-12-22 `651945c1` Document head, before | 3.4 s | 490 ms | 189 MB | – | 17.6 ms | 22.4 ms | 372 ms | 4.72 ms | 673 ms | 59.9 MB | 234 MB | 217 MB |
| 2026-12-22 `1ca7400f` Search text, main | 3.1 s | 556 ms | 189 MB | – | – | – | – | – | 858 ms | 60.4 MB | 172 MB | 162 MB |
| 2026-12-22 `5ef5159d` Search text, after | 4.0 s | 765 ms | 189 MB | – | – | – | – | – | 1 000 ms | 60.6 MB | 170 MB | 164 MB |
| 2026-12-22 `abb47f80` Search text, before | 3.0 s | 522 ms | 188 MB | – | – | – | – | – | 710 ms | 60.5 MB | 169 MB | 161 MB |
| 2026-12-30 `e6ec5a07` Allocation batch | 2.3 s | 445 ms | 126 MB | – | 16.0 ms | 17.4 ms | 226 ms | 2.72 ms | 660 ms | 62.3 MB | 278 MB | 278 MB |
| 2026-12-31 `9c709a9d` SQLite search ranks from bytes | 6.7 s | 1 215 ms | 126 MB | – | 52.1 ms | 52.5 ms | 542 ms | 7.21 ms | 996 ms | 65.0 MB | 278 MB | 262 MB |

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

## small, the small site, AMD Ryzen 9 5900HS with Radeon Graphics, 8 threads, 16 GB

| Run | First seed | Unchanged seed | Allocated | Statements | Autosave | Publish | Publish 50 | A page | Start | Empty | At most | After the work |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 2027-01-01 `cc07186a` CPU and memory pass, before | 3.7 s | 802 ms | 121 MB | – | 12.6 ms | 38.7 ms | 359 ms | 4.50 ms | 1 189 ms | 65.5 MB | 257 MB | 258 MB |
| 2027-01-01 `448df698` CPU and memory pass, after | 3.5 s | 644 ms | 63.4 MB | – | 16.4 ms | 41.3 ms | 373 ms | 3.58 ms | 1 150 ms | 65.3 MB | 267 MB | 273 MB |

## vps, the small site, AMD Ryzen 9 5900HS with Radeon Graphics, 8 threads, 16 GB

| Run | First seed | Unchanged seed | Allocated | Statements | Autosave | Publish | Publish 50 | A page | Start | Empty | At most | After the work |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 2027-01-01 `cc07186a` CPU and memory pass, before | 4.3 s | 651 ms | 121 MB | 61.8 | 37.9 ms | 63.6 ms | 373 ms | 8.83 ms | 1 357 ms | 75.2 MB | 263 MB | 264 MB |
| 2027-01-01 `448df698` CPU and memory pass, after | 4.2 s | 494 ms | 66.2 MB | 62.2 | 37.9 ms | 60.3 ms | 373 ms | 7.70 ms | 1 360 ms | 74.5 MB | 253 MB | 248 MB |
