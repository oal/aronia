# Everyday work, release by release

Written by `scripts/perf/release.sh` from the results in [releases](releases): don't edit it. Every release is measured on the same
small machine by the same harness; what the columns mean is in [actions.md](actions.md#releases). "Allocated" and "Statements" are of the seed that
changes nothing. Times are p50. "Empty", "At most" and "After the work" are the host's memory. A dash is something the release didn't have.

## vps, Intel(R) Core(TM) i5-6500T CPU @ 2.50GHz, 2 threads, 2 GB

| Release | First seed | Unchanged seed | Allocated | Statements | Autosave | Publish | Publish 50 | A page | Start | A page allocates | 1 000 pages | A cached page | 1 000 cached pages | Empty | At most | After the work |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| [0.1.0-preview.1](releases/0.1.0-preview.1) `ede13e11` | 7.2 s | 1 448 ms | 317 MB | 1 411 | 40.2 ms | 65.5 ms | 729 ms | – | 2 038 ms | – | – | – | – | 58.6 MB | 224 MB | 199 MB |
| [0.1.0-preview.2](releases/0.1.0-preview.2) `a879a7c3` | 7.8 s | 2 043 ms | 506 MB | 1 461 | 44.2 ms | 71.0 ms | 843 ms | – | 2 062 ms | – | – | – | – | 59.9 MB | 232 MB | 209 MB |
| [0.1.0-preview.3](releases/0.1.0-preview.3) `67faa500` | 7.8 s | 2 077 ms | 507 MB | 1 457 | 44.5 ms | 68.9 ms | 865 ms | – | 2 101 ms | – | – | – | – | 60.0 MB | 234 MB | 208 MB |
| [0.1.0-preview.4](releases/0.1.0-preview.4) `d21bd1f4` | 8.1 s | 2 124 ms | 507 MB | 1 457 | 44.8 ms | 78.3 ms | 886 ms | 63.9 ms | 2 284 ms | 12.2 MB | 35.4 s | – | – | 68.1 MB | 431 MB | 385 MB |
| [0.1.0-preview.5](releases/0.1.0-preview.5) `40d893ab` | 8.0 s | 2 181 ms | 508 MB | 1 542 | 44.6 ms | 78.0 ms | 951 ms | 64.8 ms | 2 276 ms | 12.4 MB | 36.6 s | – | – | 70.0 MB | 343 MB | 312 MB |
| [0.1.0-preview.6](releases/0.1.0-preview.6) `2ae81f2f` | 8.1 s | 2 197 ms | 510 MB | 1 542 | 45.2 ms | 76.8 ms | 939 ms | 66.1 ms | 2 315 ms | 12.4 MB | 36.2 s | – | – | 68.5 MB | 371 MB | 307 MB |
| [0.1.0-preview.7](releases/0.1.0-preview.7) `a52dca75` | 8.1 s | 2 187 ms | 508 MB | 1 542 | 46.1 ms | 78.0 ms | 938 ms | 65.6 ms | 2 329 ms | 12.4 MB | 36.7 s | – | – | 68.4 MB | 338 MB | 301 MB |
| [0.1.0-preview.8](releases/0.1.0-preview.8) `8cfae52f` | 8.4 s | 2 171 ms | 509 MB | 1 542 | 45.5 ms | 77.6 ms | 942 ms | 64.9 ms | 2 292 ms | 12.4 MB | 35.7 s | – | – | 70.4 MB | 395 MB | 370 MB |
| [0.1.0-preview.9](releases/0.1.0-preview.9) `21699ad2` | 8.4 s | 2 186 ms | 511 MB | 1 542 | 47.8 ms | 81.0 ms | 1 184 ms | 64.3 ms | 2 357 ms | 12.4 MB | 36.4 s | – | – | 67.4 MB | 360 MB | 324 MB |
| [0.1.0-preview.10](releases/0.1.0-preview.10) `b90f8696` | 7.8 s | 878 ms | 187 MB | 77.8 | 47.5 ms | 84.8 ms | 1 301 ms | 42.0 ms | 2 341 ms | 2.56 MB | 25.1 s | – | – | 71.2 MB | 215 MB | 192 MB |
| [0.1.0-preview.11](releases/0.1.0-preview.11) `0deefeeb` | 7.7 s | 874 ms | 186 MB | 79.6 | 52.5 ms | 84.8 ms | 1 279 ms | 41.7 ms | 2 310 ms | 2.53 MB | 25.2 s | – | – | 73.2 MB | 208 MB | 190 MB |
| [0.1.0-preview.12](releases/0.1.0-preview.12) `9d3583c4` | 7.9 s | 878 ms | 187 MB | 78.6 | 50.2 ms | 82.8 ms | 1 375 ms | 41.9 ms | 2 381 ms | 2.54 MB | 25.1 s | – | – | 72.1 MB | 216 MB | 187 MB |
| [0.1.0-preview.13](releases/0.1.0-preview.13) `6261a9d4` | 7.7 s | 888 ms | 187 MB | 78.6 | 49.4 ms | 86.5 ms | 1 380 ms | 42.6 ms | 2 372 ms | 2.53 MB | 25.0 s | – | – | 71.3 MB | 209 MB | 183 MB |
| [0.1.0-preview.14](releases/0.1.0-preview.14) `064947b4` | 7.7 s | 909 ms | 188 MB | 78.6 | 50.5 ms | 86.4 ms | 1 374 ms | 43.1 ms | 2 384 ms | 2.54 MB | 25.2 s | – | – | 71.7 MB | 212 MB | 188 MB |
| [0.1.0-preview.15](releases/0.1.0-preview.15) `1144467a` | 7.9 s | 896 ms | 187 MB | 78.6 | 51.9 ms | 83.0 ms | 1 378 ms | 42.9 ms | 2 366 ms | 2.58 MB | 25.2 s | – | – | 74.4 MB | 212 MB | 186 MB |
| [0.1.0-preview.16](releases/0.1.0-preview.16) `1ca7400f` | 7.9 s | 886 ms | 188 MB | 78.6 | 50.2 ms | 84.7 ms | 1 367 ms | 43.7 ms | 2 414 ms | 2.59 MB | 25.6 s | – | – | 72.9 MB | 209 MB | 193 MB |
| [0.1.0-preview.17](releases/0.1.0-preview.17) `5cc3daef` | 8.4 s | 898 ms | 187 MB | 77.8 | 52.8 ms | 83.2 ms | 1 179 ms | 30.0 ms | 2 068 ms | 2.60 MB | 18.5 s | – | – | 66.2 MB | 220 MB | 197 MB |
| [0.1.0-preview.18](releases/0.1.0-preview.18) `c43fdeef` | 8.5 s | 912 ms | 187 MB | 77.8 | 52.0 ms | 84.8 ms | 1 195 ms | 30.4 ms | 2 066 ms | 2.60 MB | 18.6 s | – | – | 66.6 MB | 221 MB | 198 MB |
| [0.1.0-preview.19](releases/0.1.0-preview.19) `c99f07a8` | 8.5 s | 896 ms | 184 MB | 77.4 | 51.3 ms | 83.7 ms | 813 ms | 14.8 ms | 2 101 ms | 2.24 MB | 10.9 s | 0.70 ms | 271 ms | 71.2 MB | 223 MB | 204 MB |
| [0.1.0-preview.20](releases/0.1.0-preview.20) `4c4b849f` | 8.6 s | 910 ms | 186 MB | 77.4 | 49.5 ms | 79.4 ms | 795 ms | 14.9 ms | 2 103 ms | 2.24 MB | 10.7 s | 0.74 ms | 248 ms | 72.1 MB | 231 MB | 205 MB |
| [0.1.0-preview.21](releases/0.1.0-preview.21) `fd8eef32` | 8.6 s | 916 ms | 182 MB | 65.4 | 54.6 ms | 78.9 ms | 803 ms | 14.6 ms | 2 404 ms | 2.25 MB | 11.3 s | 0.71 ms | 241 ms | 76.6 MB | 235 MB | 235 MB |
| [0.1.0-preview.22](releases/0.1.0-preview.22) `1ab46fc5` | 8.4 s | 898 ms | 182 MB | 65.4 | 54.1 ms | 78.2 ms | 826 ms | 14.7 ms | 2 453 ms | 2.24 MB | 11.3 s | 0.80 ms | 268 ms | 77.2 MB | 236 MB | 226 MB |
| [0.1.0-preview.23](releases/0.1.0-preview.23) `f829fa1b` | 8.4 s | 952 ms | 184 MB | 64.6 | 53.5 ms | 81.7 ms | 823 ms | 15.3 ms | 2 461 ms | 2.23 MB | 11.3 s | 0.72 ms | 251 ms | 77.5 MB | 241 MB | 225 MB |
| [0.1.0-preview.24](releases/0.1.0-preview.24) `f6a8ba27` | 8.4 s | 936 ms | 185 MB | 65.4 | 55.4 ms | 78.4 ms | 811 ms | 15.4 ms | 2 518 ms | 2.24 MB | 11.4 s | 0.78 ms | 268 ms | 77.9 MB | 244 MB | 228 MB |
| [0.1.0-preview.25](releases/0.1.0-preview.25) `c23920c5` | 8.2 s | 968 ms | 125 MB | 67.8 | 52.8 ms | 87.4 ms | 790 ms | 14.7 ms | 2 536 ms | 1.85 MB | 10.5 s | 0.79 ms | 258 ms | 72.5 MB | 256 MB | 254 MB |
| [0.1.0-preview.26](releases/0.1.0-preview.26) `caf2175e` | 8.8 s | 979 ms | 127 MB | 68.8 | 56.4 ms | 89.8 ms | 836 ms | 14.9 ms | 2 609 ms | 1.87 MB | 10.6 s | 0.75 ms | 271 ms | 79.1 MB | 263 MB | 247 MB |
| [0.1.0-preview.27](releases/0.1.0-preview.27) `fc585b56` | 7.0 s | 964 ms | 122 MB | 66.6 | 57.8 ms | 83.2 ms | 640 ms | 14.4 ms | 2 438 ms | 1.83 MB | 10.5 s | 0.65 ms | 240 ms | 74.9 MB | 261 MB | 245 MB |
| [0.1.0-preview.28](releases/0.1.0-preview.28) `90e1f761` | 7.1 s | 956 ms | 121 MB | 68.8 | 56.0 ms | 87.4 ms | 651 ms | 14.7 ms | 2 423 ms | 1.77 MB | 10.1 s | 0.74 ms | 260 ms | 74.6 MB | 260 MB | 258 MB |
| [0.1.0-preview.29](releases/0.1.0-preview.29) `6983460b` | 6.9 s | 720 ms | 65.6 MB | 64.0 | 55.7 ms | 81.0 ms | 653 ms | 14.3 ms | 2 433 ms | 1.16 MB | 8.0 s | 0.71 ms | 263 ms | 76.1 MB | 259 MB | 259 MB |

## small, Intel(R) Core(TM) i5-6500T CPU @ 2.50GHz, 2 threads, 2 GB

| Release | First seed | Unchanged seed | Allocated | Statements | Autosave | Publish | Publish 50 | A page | Start | A page allocates | 1 000 pages | A cached page | 1 000 cached pages | Empty | At most | After the work |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| [0.1.0-preview.9](releases/0.1.0-preview.9) `21699ad2` | 6.4 s | 2 646 ms | 512 MB | – | 23.5 ms | 32.8 ms | 724 ms | 28.7 ms | 1 939 ms | 12.3 MB | 35.1 s | – | – | 60.8 MB | 274 MB | 244 MB |
| [0.1.0-preview.10](releases/0.1.0-preview.10) `b90f8696` | 6.5 s | 1 213 ms | 189 MB | – | 21.1 ms | 31.7 ms | 835 ms | 14.3 ms | 1 980 ms | 2.80 MB | 18.5 s | – | – | 61.5 MB | 218 MB | 189 MB |
| [0.1.0-preview.11](releases/0.1.0-preview.11) `0deefeeb` | 6.5 s | 1 190 ms | 188 MB | – | 28.1 ms | 30.3 ms | 861 ms | 14.9 ms | 1 935 ms | 2.77 MB | 18.7 s | – | – | 61.6 MB | 212 MB | 188 MB |
| [0.1.0-preview.12](releases/0.1.0-preview.12) `9d3583c4` | 6.6 s | 1 192 ms | 189 MB | – | 26.0 ms | 31.6 ms | 889 ms | 14.7 ms | 2 016 ms | 2.78 MB | 18.2 s | – | – | 61.9 MB | 216 MB | 187 MB |
| [0.1.0-preview.13](releases/0.1.0-preview.13) `6261a9d4` | 6.6 s | 1 174 ms | 188 MB | – | 25.2 ms | 27.6 ms | 903 ms | 14.6 ms | 1 993 ms | 2.77 MB | 17.5 s | – | – | 62.1 MB | 208 MB | 190 MB |
| [0.1.0-preview.14](releases/0.1.0-preview.14) `064947b4` | 6.6 s | 1 196 ms | 188 MB | – | 27.1 ms | 29.6 ms | 905 ms | 15.1 ms | 1 965 ms | 2.78 MB | 18.7 s | – | – | 62.3 MB | 219 MB | 189 MB |
| [0.1.0-preview.15](releases/0.1.0-preview.15) `1144467a` | 6.6 s | 1 190 ms | 188 MB | – | 24.5 ms | 30.2 ms | 929 ms | 14.6 ms | 1 999 ms | 2.79 MB | 18.0 s | – | – | 62.4 MB | 195 MB | 193 MB |
| [0.1.0-preview.16](releases/0.1.0-preview.16) `1ca7400f` | 6.7 s | 1 178 ms | 189 MB | – | 24.9 ms | 31.6 ms | 944 ms | 14.6 ms | 2 053 ms | 2.80 MB | 17.7 s | – | – | 62.6 MB | 212 MB | 191 MB |
| [0.1.0-preview.17](releases/0.1.0-preview.17) `5cc3daef` | 8.3 s | 1 151 ms | 188 MB | – | 26.2 ms | 29.6 ms | 1 073 ms | 8.90 ms | 1 650 ms | 2.80 MB | 12.1 s | – | – | 60.6 MB | 223 MB | 197 MB |
| [0.1.0-preview.18](releases/0.1.0-preview.18) `c43fdeef` | 7.4 s | 1 209 ms | 189 MB | – | 31.0 ms | 33.7 ms | 983 ms | 9.25 ms | 1 641 ms | 2.81 MB | 12.3 s | – | – | 60.1 MB | 229 MB | 200 MB |
| [0.1.0-preview.19](releases/0.1.0-preview.19) `c99f07a8` | 7.4 s | 1 193 ms | 189 MB | – | 27.5 ms | 33.5 ms | 913 ms | 8.98 ms | 1 667 ms | 2.44 MB | 11.3 s | 0.63 ms | 318 ms | 60.6 MB | 227 MB | 204 MB |
| [0.1.0-preview.20](releases/0.1.0-preview.20) `4c4b849f` | 7.3 s | 1 208 ms | 189 MB | – | 30.6 ms | 33.5 ms | 806 ms | 8.55 ms | 1 705 ms | 2.46 MB | 11.1 s | 0.67 ms | 315 ms | 61.2 MB | 212 MB | 198 MB |
| [0.1.0-preview.21](releases/0.1.0-preview.21) `fd8eef32` | 7.4 s | 1 244 ms | 186 MB | – | 22.2 ms | 29.2 ms | 808 ms | 8.64 ms | 1 831 ms | 2.45 MB | 11.3 s | 0.62 ms | 311 ms | 62.5 MB | 233 MB | 219 MB |
| [0.1.0-preview.22](releases/0.1.0-preview.22) `1ab46fc5` | 7.5 s | 1 253 ms | 186 MB | – | 24.3 ms | 35.5 ms | 840 ms | 8.84 ms | 1 895 ms | 2.46 MB | 11.4 s | 0.69 ms | 323 ms | 63.0 MB | 236 MB | 202 MB |
| [0.1.0-preview.23](releases/0.1.0-preview.23) `f829fa1b` | 7.1 s | 1 201 ms | 188 MB | – | 24.3 ms | 34.3 ms | 850 ms | 8.62 ms | 1 914 ms | 2.46 MB | 11.1 s | 0.74 ms | 348 ms | 63.0 MB | 244 MB | 244 MB |
| [0.1.0-preview.24](releases/0.1.0-preview.24) `f6a8ba27` | 7.3 s | 1 239 ms | 187 MB | – | 28.3 ms | 34.2 ms | 804 ms | 8.79 ms | 1 906 ms | 2.46 MB | 11.4 s | 0.65 ms | 332 ms | 62.9 MB | 237 MB | 230 MB |
| [0.1.0-preview.25](releases/0.1.0-preview.25) `c23920c5` | 6.6 s | 1 203 ms | 126 MB | – | 27.3 ms | 30.1 ms | 715 ms | 9.70 ms | 1 951 ms | 1.95 MB | 12.2 s | 0.67 ms | 296 ms | 65.5 MB | 224 MB | 210 MB |
| [0.1.0-preview.26](releases/0.1.0-preview.26) `caf2175e` | 6.9 s | 1 272 ms | 128 MB | – | 23.5 ms | 34.3 ms | 736 ms | 9.73 ms | 2 021 ms | 1.96 MB | 12.2 s | 0.67 ms | 314 ms | 67.8 MB | 262 MB | 245 MB |
| [0.1.0-preview.27](releases/0.1.0-preview.27) `fc585b56` | 5.7 s | 1 212 ms | 121 MB | – | 24.9 ms | 36.2 ms | 489 ms | 6.94 ms | 1 860 ms | 1.80 MB | 9.0 s | 0.63 ms | 306 ms | 66.1 MB | 234 MB | 216 MB |
| [0.1.0-preview.28](releases/0.1.0-preview.28) `90e1f761` | 5.7 s | 1 189 ms | 121 MB | – | 19.2 ms | 28.3 ms | 486 ms | 7.12 ms | 1 891 ms | 1.75 MB | 9.1 s | 0.63 ms | 327 ms | 65.9 MB | 256 MB | 240 MB |
| [0.1.0-preview.29](releases/0.1.0-preview.29) `6983460b` | 5.4 s | 934 ms | 63.5 MB | – | 23.3 ms | 38.9 ms | 458 ms | 6.58 ms | 1 932 ms | 1.11 MB | 7.0 s | 0.56 ms | 314 ms | 66.7 MB | 245 MB | 217 MB |
