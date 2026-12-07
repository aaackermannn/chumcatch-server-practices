# Network profile

- Duration: 60.0 s, 1201 send ticks (20.0/s)
- World: 48 chums, 24 altars, 8 craters, seed 20261206; 8 players; send rate 20/s
- Generated: 2026-12-06 20:00 UTC

## Per player, by replication flags

| Flags | Players | Out, KB/s | WORLD, KB/s | STATE, KB/s | Updates/s |
|---|---:|---:|---:|---:|---:|
| None (baseline) | 8 | 42.0 | 37.5 | 4.4 | 1600 |

## Outgoing by packet type (all players)

| Type | Packets/s | KB/s | Avg size, B | Share |
|---|---:|---:|---:|---:|
| World | 320.1 | 300.1 | 960 | 89.2 % |
| State | 160.1 | 35.5 | 227 | 10.6 % |
| Roster | 7.9 | 0.7 | 90 | 0.2 % |
| **Total** | 488.1 | 336.3 | | |

## Incoming by packet type

| Type | Packets/s | KB/s |
|---|---:|---:|
| Movement | 234.5 | 19.0 |

## WORLD updates by object kind

| Kind | Updates/s | KB/s | Avg update, B |
|---|---:|---:|---:|
| Chum | 7683 | 172.6 | 23.0 |
| Altar | 3842 | 86.3 | 23.0 |
| Crater | 1281 | 28.8 | 23.0 |

## Fields in updates

| Field | Per second | Share of updates |
|---|---:|---:|
| Create | 12805 | 100 % |
| Position | 12805 | 100 % |
| Heading | 12805 | 100 % |
| Speed | 12805 | 100 % |
| State | 12805 | 100 % |
| Extra | 12805 | 100 % |

## Heaviest objects

| Id | Kind | Updates/s | B/s |
|---:|---|---:|---:|
| 1 | Altar | 160.1 | 3682 |
| 2 | Altar | 160.1 | 3682 |
| 3 | Altar | 160.1 | 3682 |
| 4 | Altar | 160.1 | 3682 |
| 5 | Altar | 160.1 | 3682 |
| 6 | Altar | 160.1 | 3682 |
| 7 | Altar | 160.1 | 3682 |
| 8 | Altar | 160.1 | 3682 |
| 9 | Altar | 160.1 | 3682 |
| 10 | Altar | 160.1 | 3682 |

## Server work

- Objects compared: 12805/s; skipped as dormant: 0/s
- Replication time: 0.557 ms per tick for all players (max 24.591 ms for one player)
- "Gone" updates: 0.0/s
