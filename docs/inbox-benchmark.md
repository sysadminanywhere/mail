# Measuring the unified inbox

Run from the repository root in Release mode.

```powershell
dotnet run --project tests/Mail.SmokeTests -c Release -- benchmark 100000
dotnet run --project tests/Mail.SmokeTests -c Release --no-build -- benchmark 500000
```

The runner creates a temporary profile with one account, one inbox, unique message IDs and short plain-text bodies. Every thousandth message contains the search phrase. It checks both result counts and removes the profile after a successful run. No mail server is needed.

Each run builds the search and conversation indexes, reads the inbox, searches for a phrase and loads the conversation context for those matches. Query timings include construction of the returned objects. They exclude seeding, grouping and sorting in the view model, and rendering. Managed allocations measure cumulative bytes allocated during the query and can exceed live heap size.

## Local Windows measurements

The baseline used the same synthetic inbox before the account and folder sharing changes. Results are one run per configuration. Disk, caching and application load affect timings.

| Messages | Operation | Baseline (ms) | Indexed build (ms) | Baseline (MiB allocated) | Indexed build (MiB allocated) |
| ---: | --- | ---: | ---: | ---: | ---: |
| 100,000 | Inbox | 1302 | 641 | 125.6 | 56.9 |
| 100,000 | Body search | 312 | 8 | 157.3 | 0.2 |
| 500,000 | Inbox | 5558 | 2776 | 626.0 | 282.7 |
| 500,000 | Body search | 1021 | 23 | 786.5 | 0.7 |

Immediately before adding FTS5, body search took 291 ms and 1088 ms respectively. The initial background index build adds work and disk usage. Only new and changed messages are queued for subsequent indexing.

| Messages | Initial indexing (ms) | Matches | Additional conversation lookup (ms) |
| ---: | ---: | ---: | ---: |
| 100,000 | 5939 | 100 | 8 |
| 500,000 | 50486 | 500 | 29 |

These fixtures have standalone messages. Deep threads, longer HTML bodies and common search phrases may take more time. The smoke tests separately cover linked replies across folders, missing intermediate messages and identical references in different accounts. While indexing is incomplete or a search returns over 5,000 matches, Mail reads the full conversation context to preserve grouping. Terms shorter than three Unicode characters use a direct scan.
