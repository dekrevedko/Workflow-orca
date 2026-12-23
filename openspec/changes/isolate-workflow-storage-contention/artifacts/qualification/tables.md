## Burst trials

| Run | Store | Mode | Trial | Submit ms | p95 ms | p99 ms | Output ms | Drain ms | CPU ms | MiB | Requests | SQL calls |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| r1 | InMemory | grouped | 1 | 341.0 | 304.61 | 322.96 | 3181.91 | 20.53 | 1187.5 | 75.05 | 341 | — |
| r1 | InMemory | disabled | 2 | 317.06 | 283.96 | 299.86 | 3178.38 | 41.69 | 937.5 | 79.74 | 444 | — |
| r1 | InMemory | flow | 3 | 304.86 | 268.84 | 292.78 | 3173.02 | 31.98 | 1453.12 | 74.14 | 296 | — |
| r1 | InMemory | flow | 4 | 353.74 | 313.59 | 338.59 | 3205.36 | 42.36 | 1593.75 | 74.77 | 365 | — |
| r1 | InMemory | disabled | 5 | 364.58 | 331.7 | 349.75 | 3198.67 | 26.6 | 1343.75 | 76.96 | 454 | — |
| r1 | InMemory | grouped | 6 | 342.73 | 309.04 | 328.32 | 3172.92 | 26.43 | 1468.75 | 74.03 | 304 | — |
| r1 | PostgreSql | grouped | 1 | 1439.54 | 1010.56 | 1042.1 | 7793.92 | 89.13 | 10078.12 | 219.55 | 214 | 48920 |
| r1 | PostgreSql | disabled | 2 | 1684.74 | 1297.04 | 1359.16 | 6613.33 | 279.44 | 11968.75 | 242.32 | 291 | 53486 |
| r1 | PostgreSql | flow | 3 | 1484.93 | 1030.54 | 1121.22 | 5754.23 | 39.36 | 10062.5 | 218.45 | 224 | 48152 |
| r1 | PostgreSql | flow | 4 | 1229.08 | 972.05 | 1014.81 | 5370.39 | 77.58 | 9109.38 | 209.04 | 227 | 48284 |
| r1 | PostgreSql | disabled | 5 | 1203.67 | 967.47 | 1022.99 | 5881.21 | 219.14 | 10578.12 | 243.31 | 332 | 53929 |
| r1 | PostgreSql | grouped | 6 | 1154.08 | 862.17 | 908.0 | 5484.54 | 45.65 | 9843.75 | 216.67 | 225 | 47972 |
| r1 | SqlServer | grouped | 1 | failed | — | — | — | — | — | — | — | — |
| r1 | SqlServer | disabled | 2 | failed | — | — | — | — | — | — | — | — |
| r1 | SqlServer | flow | 3 | failed | — | — | — | — | — | — | — | — |
| r1 | SqlServer | flow | 4 | failed | — | — | — | — | — | — | — | — |
| r1 | SqlServer | disabled | 5 | failed | — | — | — | — | — | — | — | — |
| r1 | SqlServer | grouped | 6 | failed | — | — | — | — | — | — | — | — |
| r2 | SqlServer | grouped | 1 | 10212.53 | 8988.91 | 9173.15 | 55291.31 | 3555.01 | 16796.88 | 780.32 | 144 | 45492 |
| r2 | SqlServer | disabled | 2 | failed | — | — | — | — | — | — | — | — |
| r2 | SqlServer | flow | 3 | 6460.29 | 5305.1 | 5378.93 | 49491.21 | 1216.53 | 17953.12 | 752.27 | 146 | 44535 |
| r2 | SqlServer | flow | 4 | 6718.09 | 4742.94 | 5160.25 | 40485.96 | 1914.87 | 17921.88 | 738.95 | 150 | 44206 |
| r2 | SqlServer | disabled | 5 | failed | — | — | — | — | — | — | — | — |
| r2 | SqlServer | grouped | 6 | 5067.75 | 4065.97 | 4331.67 | 34508.23 | 1609.17 | 16828.12 | 739.35 | 148 | 43211 |
| r3 | SqlServer | grouped | 1 | 3563.08 | 2768.19 | 2874.94 | 28650.7 | 1104.84 | 15796.88 | 727.04 | 145 | 42418 |
| r3 | SqlServer | disabled | 2 | 3766.96 | 2785.56 | 2937.16 | 32048.91 | 5427.89 | 18578.12 | 780.43 | 173 | 45654 |
| r3 | SqlServer | flow | 3 | 5890.91 | 4805.53 | 4935.93 | 41555.84 | 1739.51 | 19609.38 | 763.19 | 144 | 43556 |
| r3 | SqlServer | flow | 4 | 9130.46 | 6988.88 | 7750.43 | 56799.67 | 1879.34 | 18609.38 | 775.5 | 147 | 46106 |
| r3 | SqlServer | disabled | 5 | 7453.55 | 6570.7 | 7041.9 | 61986.67 | 3936.61 | 17796.88 | 871.74 | 180 | 50436 |
| r3 | SqlServer | grouped | 6 | 8491.55 | 5857.58 | 6135.29 | 60544.57 | 1121.81 | 15812.5 | 807.7 | 141 | 45393 |

## Barrier observations

| Run | Store | Schedule | Round | Writer wait | Peer wait | Before release | Peer ms | Fresh process |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| storage1 | PostgreSql | authority | 1 | Lock/advisory | — | True | 876.18 | True |
| storage1 | PostgreSql | append | 1 | Lock/advisory | — | True | 197.58 | True |
| storage1 | PostgreSql | matching | 1 | Lock/advisory | Lock/advisory | False | 31.73 | True |
| storage1 | PostgreSql | conflict | 1 | Lock/advisory | Lock/advisory | False | 43.95 | True |
| storage1 | PostgreSql | wait-absent | 1 | Lock/advisory | — | True | 152.77 | True |
| storage1 | PostgreSql | wait-existing | 1 | Lock/advisory | — | True | 166.55 | True |
| storage1 | PostgreSql | authority | 2 | Lock/advisory | — | True | 89.94 | True |
| storage1 | PostgreSql | append | 2 | Lock/advisory | — | True | 90.27 | True |
| storage1 | PostgreSql | matching | 2 | Lock/advisory | Lock/advisory | False | 30.4 | True |
| storage1 | PostgreSql | conflict | 2 | Lock/advisory | Lock/advisory | False | 15.38 | True |
| storage1 | PostgreSql | wait-absent | 2 | Lock/advisory | — | True | 243.04 | True |
| storage1 | PostgreSql | wait-existing | 2 | Lock/advisory | — | True | 150.06 | True |
| storage1 | PostgreSql | authority | 3 | Lock/advisory | — | True | 105.78 | True |
| storage1 | PostgreSql | append | 3 | Lock/advisory | — | True | 88.83 | True |
| storage1 | PostgreSql | matching | 3 | Lock/advisory | Lock/advisory | False | 15.09 | True |
| storage1 | PostgreSql | conflict | 3 | Lock/advisory | Lock/advisory | False | 15.96 | True |
| storage1 | PostgreSql | wait-absent | 3 | Lock/advisory | — | True | 121.11 | True |
| storage1 | PostgreSql | wait-existing | 3 | Lock/advisory | — | True | 107.15 | True |
| storage1 | SqlServer | authority | 1 | LCK_M_X/APP | — | failed | — | — |
| storage1 | SqlServer | append | 1 | LCK_M_X/APP | — | True | 2417.13 | True |
| storage1 | SqlServer | matching | 1 | LCK_M_X/APP | LCK_M_X/APP | False | 109.45 | True |
| storage1 | SqlServer | conflict | 1 | LCK_M_X/APP | LCK_M_X/APP | False | 123.15 | True |
| storage1 | SqlServer | wait-absent | 1 | LCK_M_X/APP | — | True | 1064.07 | True |
| storage1 | SqlServer | wait-existing | 1 | LCK_M_X/APP | — | failed | — | — |
| storage1 | SqlServer | authority | 2 | LCK_M_X/APP | — | True | 2315.24 | True |
| storage1 | SqlServer | append | 2 | LCK_M_X/APP | — | True | 2092.51 | True |
| storage1 | SqlServer | matching | 2 | LCK_M_X/APP | LCK_M_X/APP | False | 91.77 | True |
| storage1 | SqlServer | conflict | 2 | LCK_M_X/APP | LCK_M_X/APP | False | 124.76 | True |
| storage1 | SqlServer | wait-absent | 2 | LCK_M_X/APP | — | True | 1305.48 | True |
| storage1 | SqlServer | wait-existing | 2 | LCK_M_X/APP | — | True | 1552.74 | True |
| storage1 | SqlServer | authority | 3 | LCK_M_X/APP | — | True | 2080.54 | True |
| storage1 | SqlServer | append | 3 | LCK_M_X/APP | — | True | 2163.75 | True |
| storage1 | SqlServer | matching | 3 | LCK_M_X/APP | LCK_M_X/APP | False | 109.74 | True |
| storage1 | SqlServer | conflict | 3 | LCK_M_X/APP | LCK_M_X/APP | False | 78.84 | True |
| storage1 | SqlServer | wait-absent | 3 | LCK_M_X/APP | — | True | 1033.52 | True |
| storage1 | SqlServer | wait-existing | 3 | LCK_M_X/APP | — | True | 961.41 | True |
| r2 | SqlServer | authority | 1 | LCK_M_X/APP | — | True | 987.33 | True |
| r2 | SqlServer | append | 1 | LCK_M_X/APP | — | True | 670.49 | True |
| r2 | SqlServer | matching | 1 | LCK_M_X/APP | LCK_M_X/APP | False | 76.23 | True |
| r2 | SqlServer | conflict | 1 | LCK_M_X/APP | LCK_M_X/APP | False | 61.35 | True |
| r2 | SqlServer | wait-absent | 1 | LCK_M_X/APP | — | True | 640.29 | True |
| r2 | SqlServer | wait-existing | 1 | LCK_M_X/APP | — | True | 580.47 | True |
| r2 | SqlServer | authority | 2 | LCK_M_X/APP | — | True | 494.09 | True |
| r2 | SqlServer | append | 2 | LCK_M_X/APP | — | True | 449.44 | True |
| r2 | SqlServer | matching | 2 | LCK_M_X/APP | LCK_M_X/APP | False | 46.74 | True |
| r2 | SqlServer | conflict | 2 | LCK_M_X/APP | LCK_M_X/APP | False | 46.2 | True |
| r2 | SqlServer | wait-absent | 2 | LCK_M_X/APP | — | True | 467.18 | True |
| r2 | SqlServer | wait-existing | 2 | LCK_M_X/APP | — | True | 586.21 | True |
| r2 | SqlServer | authority | 3 | LCK_M_X/APP | — | True | 434.83 | True |
| r2 | SqlServer | append | 3 | LCK_M_X/APP | — | True | 560.51 | True |
| r2 | SqlServer | matching | 3 | LCK_M_X/APP | LCK_M_X/APP | False | 46.37 | True |
| r2 | SqlServer | conflict | 3 | LCK_M_X/APP | LCK_M_X/APP | False | 47.46 | True |
| r2 | SqlServer | wait-absent | 3 | LCK_M_X/APP | — | True | 421.24 | True |
| r2 | SqlServer | wait-existing | 3 | LCK_M_X/APP | — | True | 404.69 | True |
| r3 | SqlServer | authority | 1 | LCK_M_X/APP | — | True | 1471.27 | True |
| r3 | SqlServer | append | 1 | LCK_M_X/APP | — | True | 1071.94 | True |
| r3 | SqlServer | matching | 1 | LCK_M_X/APP | LCK_M_X/APP | False | 77.69 | True |
| r3 | SqlServer | conflict | 1 | LCK_M_X/APP | LCK_M_X/APP | False | 77.34 | True |
| r3 | SqlServer | wait-absent | 1 | LCK_M_X/APP | — | True | 1925.14 | True |
| r3 | SqlServer | wait-existing | 1 | LCK_M_X/APP | — | True | 2146.97 | True |
| r3 | SqlServer | authority | 2 | LCK_M_X/APP | — | True | 1022.97 | True |
| r3 | SqlServer | append | 2 | LCK_M_X/APP | — | True | 1111.38 | True |
| r3 | SqlServer | matching | 2 | LCK_M_X/APP | LCK_M_X/APP | False | 77.18 | True |
| r3 | SqlServer | conflict | 2 | LCK_M_X/APP | LCK_M_X/APP | False | 76.81 | True |
| r3 | SqlServer | wait-absent | 2 | LCK_M_X/APP | — | True | 689.12 | True |
| r3 | SqlServer | wait-existing | 2 | LCK_M_X/APP | — | True | 697.9 | True |
| r3 | SqlServer | authority | 3 | LCK_M_X/APP | — | True | 481.27 | True |
| r3 | SqlServer | append | 3 | LCK_M_X/APP | — | True | 449.79 | True |
| r3 | SqlServer | matching | 3 | LCK_M_X/APP | LCK_M_X/APP | False | 45.79 | True |
| r3 | SqlServer | conflict | 3 | LCK_M_X/APP | LCK_M_X/APP | False | 45.99 | True |
| r3 | SqlServer | wait-absent | 3 | LCK_M_X/APP | — | True | 418.71 | True |
| r3 | SqlServer | wait-existing | 3 | LCK_M_X/APP | — | True | 393.21 | True |

## Retained history and pressure

| Run | Store | Condition | Operation | n | p95 ms | p99 ms |
| --- | --- | --- | --- | --- | --- | --- |
| r2 | SqlServer | control | headClaimRelease | 96 | 217.77 | 560.35 |
| r2 | SqlServer | control | pointTail | 96 | 3.83 | 4.19 |
| r2 | SqlServer | control | start | 96 | 513.51 | 757.31 |
| r2 | SqlServer | pressure | headClaimRelease | 96 | 196.37 | 333.57 |
| r2 | SqlServer | pressure | pointTail | 96 | 3.61 | 4.06 |
| r2 | SqlServer | pressure | start | 96 | 420.58 | 745.12 |
| r3 | SqlServer | control | headClaimRelease | 96 | 258.09 | 1746.69 |
| r3 | SqlServer | control | pointTail | 96 | 4.11 | 5.18 |
| r3 | SqlServer | control | start | 96 | 733.02 | 2024.25 |
| r3 | SqlServer | history | headClaimRelease | 96 | 271.75 | 1516.54 |
| r3 | SqlServer | history | pointTail | 96 | 3.73 | 4.95 |
| r3 | SqlServer | history | start | 96 | 1795.85 | 2389.49 |
| r3 | SqlServer | pressure | headClaimRelease | 64 | 259.16 | 1695.92 |
| r3 | SqlServer | pressure | pointTail | 64 | 3.54 | 4.16 |
| r3 | SqlServer | pressure | start | 64 | 1035.95 | 2285.31 |
| r4 | SqlServer | control | headClaimRelease | 64 | 192.98 | 564.57 |
| r4 | SqlServer | control | pointTail | 64 | 3.53 | 3.89 |
| r4 | SqlServer | control | start | 64 | 408.0 | 726.85 |
| r4 | SqlServer | history | headClaimRelease | 96 | 188.73 | 271.76 |
| r4 | SqlServer | history | pointTail | 96 | 3.73 | 4.42 |
| r4 | SqlServer | history | start | 96 | 367.27 | 414.32 |
| r4 | SqlServer | pressure | headClaimRelease | 96 | 183.73 | 224.0 |
| r4 | SqlServer | pressure | pointTail | 96 | 4.08 | 5.45 |
| r4 | SqlServer | pressure | start | 96 | 388.66 | 463.52 |
| r5 | SqlServer | control | headClaimRelease | 96 | 190.78 | 227.04 |
| r5 | SqlServer | control | pointTail | 96 | 3.71 | 6.18 |
| r5 | SqlServer | control | start | 96 | 363.48 | 442.36 |
| r5 | SqlServer | history | headClaimRelease | 96 | 186.9 | 189.16 |
| r5 | SqlServer | history | pointTail | 96 | 3.49 | 4.28 |
| r5 | SqlServer | history | start | 96 | 358.88 | 439.45 |
| r5 | SqlServer | pressure | headClaimRelease | 96 | 183.93 | 230.73 |
| r5 | SqlServer | pressure | pointTail | 96 | 3.46 | 3.99 |
| r5 | SqlServer | pressure | start | 96 | 370.73 | 421.52 |
| r6 | PostgreSql | history | headClaimRelease | 32 | 6.98 | 7.41 |
| r6 | PostgreSql | history | pointTail | 32 | 0.69 | 1.49 |
| r6 | PostgreSql | history | start | 32 | 60.16 | 61.76 |
| r6 | SqlServer | history | headClaimRelease | 32 | 1513.49 | 1825.79 |
| r6 | SqlServer | history | pointTail | 32 | 3.51 | 4.38 |
| r6 | SqlServer | history | start | 32 | 2304.04 | 2861.16 |
| storage1 | PostgreSql | control | headClaimRelease | 96 | 12.07 | 17.32 |
| storage1 | PostgreSql | control | pointTail | 96 | 1.0 | 1.99 |
| storage1 | PostgreSql | control | start | 96 | 102.71 | 136.93 |
| storage1 | PostgreSql | history | headClaimRelease | 96 | 11.2 | 12.52 |
| storage1 | PostgreSql | history | pointTail | 96 | 0.99 | 1.47 |
| storage1 | PostgreSql | history | start | 96 | 127.11 | 395.08 |
| storage1 | PostgreSql | pressure | headClaimRelease | 96 | 33.61 | 51.67 |
| storage1 | PostgreSql | pressure | pointTail | 96 | 0.83 | 0.94 |
| storage1 | PostgreSql | pressure | start | 96 | 117.88 | 431.43 |
| storage1 | SqlServer | control | headClaimRelease | 96 | 386.32 | 607.75 |
| storage1 | SqlServer | control | pointTail | 96 | 4.63 | 10 |
| storage1 | SqlServer | control | start | 96 | 2565.02 | 3035.64 |
| storage1 | SqlServer | history | headClaimRelease | 32 | 246.36 | 251.92 |
| storage1 | SqlServer | history | pointTail | 32 | 3.88 | 3.88 |
| storage1 | SqlServer | history | start | 32 | 670.8 | 673.66 |
| storage1 | SqlServer | pressure | headClaimRelease | 96 | 442.92 | 586.3 |
| storage1 | SqlServer | pressure | pointTail | 96 | 4.27 | 4.58 |
| storage1 | SqlServer | pressure | start | 96 | 2248.69 | 3456.11 |
