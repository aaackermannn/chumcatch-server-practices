"""Export safe packet metadata and server events from a local PR6 evidence directory."""
from collections import defaultdict
from pathlib import Path
from struct import unpack_from
import csv
import re
import sys

TYPES = {1: "MOVEMENT", 2: "SHOOT", 3: "ACK", 10: "KEY_EXCHANGE", 11: "ENCRYPTED",
         20: "HELLO", 21: "WELCOME", 22: "STATE", 23: "ROSTER", 24: "REJECT", 25: "BYE", 26: "WORLD"}


def write(path, headers, rows):
    with path.open("w", encoding="utf-8", newline="") as out:
        writer = csv.writer(out, lineterminator="\n")
        writer.writerow(headers.split())
        writer.writerows(rows)


def packets(path):
    # The relay emits little-endian, microsecond PCAP with raw IPv4 and UDP.
    buf = path.read_bytes()
    if buf[:4] != bytes.fromhex("d4c3b2a1") or unpack_from("<I", buf, 20)[0] != 101:
        raise ValueError(f"Unexpected PCAP format: {path}")
    pos, start, frame = 24, None, 0
    while pos < len(buf):
        sec, us, size, full = unpack_from("<4I", buf, pos)
        frame += 1
        packet = buf[pos + 16:pos + 16 + size]
        pos += 16 + size
        if len(packet) != full or full != size or packet[0] != 0x45 or packet[9] != 17:
            raise ValueError(f"Bad IPv4/UDP frame {frame}")
        src, dst, length = unpack_from(">HHH", packet, 20)
        body = packet[28:]
        typ, seq, n = unpack_from("<BHH", body)
        if 9000 not in (src, dst) or length != len(body) + 8 or n + 5 != len(body):
            raise ValueError(f"Bad game header at frame {frame}")
        now = sec * 1000000 + us
        if start is None:
            start = now
        yield (frame, now - start, "to_server" if dst == 9000 else "to_client",
               TYPES[typ], seq, len(body), full, int(b"PR6_MARKER" in body))


def events(path):
    for line in path.read_text(encoding="utf-8-sig").splitlines():
        for token, label in [("session established:", "key_exchange"), ("AUTH_FAIL", "auth_fail"),
                             (" joined at ", "joined"), ("DASH accepted", "dash_accepted"),
                             (" left, players=", "left")]:
            if token in line:
                seq = re.search(r"seq=(\d+)", line)
                move = re.search(r"input=(\d+)", line)
                more = re.search(r"\(\+(\d+) more", line)
                yield (line.split()[0], label, seq[1] if seq else "", move[1] if move else "",
                       int(more[1]) if more else 0)
                break


def export(source, dest):
    dest.mkdir(exist_ok=True, parents=True)
    frames, groups, runs, logs = [], defaultdict(list), [], []
    for case in ("before", "after", "tamper"):
        data = list(packets(source / (case + ".pcap")))
        frames.extend((case, *r) for r in data)
        for r in data:
            groups[case, r[2], r[3]].append(r[5])
        runs.append((case, len(data), sum(r[2] == "to_server" for r in data),
                     sum(r[2] == "to_client" for r in data), sum(r[5] for r in data),
                     sum(r[6] for r in data), sum(r[7] for r in data),
                     sum(r[3] == "KEY_EXCHANGE" for r in data), sum(r[3] == "ENCRYPTED" for r in data)))
        logs.extend((case, *e) for e in events(source / (case + ".server.log")))
    for case in ("android", "vps", "direct", "playit"):
        path = source / (case + "-server.txt")
        if path.exists():
            logs.extend((case, *e) for e in events(path))
    write(dest / "frames.csv", "run frame elapsed_us direction packet_type seq udp_payload_bytes ipv4_bytes marker_present", frames)
    write(dest / "summary.csv", "run packets to_server to_client udp_payload_bytes ipv4_bytes marker_packets key_exchange encrypted", runs)
    write(dest / "packet_types.csv", "run direction packet_type packets udp_payload_bytes min_bytes max_bytes",
          ((*key, len(v), sum(v), min(v), max(v)) for key, v in groups.items()))
    write(dest / "server_events.csv", "run time_utc event seq input_id additional_failures", logs)


if __name__ == "__main__":
    if len(sys.argv) != 3:
        raise SystemExit("Usage: python pr6_to_csv.py INPUT_DIR OUTPUT_DIR")
    export(Path(sys.argv[1]), Path(sys.argv[2]))
