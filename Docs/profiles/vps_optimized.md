# Network profile

- Duration: 60.0 s, 1201 send ticks (20.0/s)
- World: 48 chums, 24 altars, 8 craters, seed 20261206; 8 players; send rate 20/s
- Generated: 2026-12-06 20:01 UTC

## Per player, by replication flags

| Flags | Players | Out, KB/s | WORLD, KB/s | STATE, KB/s | Updates/s |
|---|---:|---:|---:|---:|---:|
| All | 8 | 2.8 | 0.1 | 2.6 | 3 |

## Outgoing by packet type (all players)

| Type | Packets/s | KB/s | Avg size, B | Share |
|---|---:|---:|---:|---:|
| State | 160.0 | 21.0 | 134 | 92.5 % |
| World | 20.3 | 1.0 | 50 | 4.4 % |
| Roster | 7.9 | 0.7 | 90 | 3.1 % |
| **Total** | 188.1 | 22.6 | | |

## Incoming by packet type

| Type | Packets/s | KB/s |
|---|---:|---:|
| Movement | 240.0 | 18.0 |

## WORLD updates by object kind

| Kind | Updates/s | KB/s | Avg update, B |
|---|---:|---:|---:|
| Chum | 21 | 0.2 | 9.3 |
| Altar | 2 | 0.0 | 6.1 |
| Crater | 0 | 0.0 | 8.5 |

## Fields in updates

| Field | Per second | Share of updates |
|---|---:|---:|
| Create | 2 | 7 % |
| Position | 21 | 91 % |
| Heading | 21 | 91 % |
| Speed | 21 | 91 % |
| State | 9 | 37 % |
| Extra | 2 | 7 % |
| Gone | 1 | 3 % |

## Heaviest objects

| Id | Kind | Updates/s | B/s |
|---:|---|---:|---:|
| 78 | Chum | 2.0 | 19 |
| 44 | Chum | 2.0 | 18 |
| 37 | Chum | 1.8 | 17 |
| 63 | Chum | 1.6 | 15 |
| 59 | Chum | 1.6 | 15 |
| 80 | Chum | 1.1 | 11 |
| 69 | Chum | 1.0 | 10 |
| 54 | Chum | 1.0 | 10 |
| 41 | Chum | 1.0 | 9 |
| 66 | Chum | 0.9 | 8 |

## Server work

- Objects compared: 120/s; skipped as dormant: 418/s
- Replication time: 0.097 ms per tick for all players (max 1.570 ms for one player)
- "Gone" updates: 0.7/s
