"""Converts the practice 5 profiles (Markdown written by NetProfiler / ReplicationBench) to CSV."""
import csv, os, re, sys

repo = sys.argv[1]
prof = os.path.join(repo, "Docs", "profiles")
out = os.path.join(repo, "telemetry", "pr5")


def tables(text):
    """[(heading, [header], [[cells]])] for every Markdown table, heading = the nearest ## above it."""
    res, heading, rows = [], None, None
    for line in text.splitlines():
        if line.startswith("## "):
            heading = line[3:].strip()
        if line.startswith("|"):
            cells = [c.strip() for c in line.strip().strip("|").split("|")]
            if rows is None:
                rows = [cells]
            elif not all(re.fullmatch(r":?-+:?", c) for c in cells):
                rows.append(cells)
        elif rows is not None:
            res.append((heading, rows[0], rows[1:]))
            rows = None
    if rows is not None:
        res.append((heading, rows[0], rows[1:]))
    return res


def snake(h):
    h = h.lower().replace("kb/s", "kbps").replace("b/s", "bps").replace("/s", "_per_s").replace("/tick", "_per_tick")
    h = h.replace("avg", "avg").replace(", b", "_bytes").replace(", m", "_m").replace(", ms", "_ms")
    h = re.sub(r"[^a-z0-9]+", "_", h).strip("_")
    return h


def clean(v):
    v = v.replace("**", "").strip()
    v = re.sub(r"\s*%$", "", v)
    return v


def write(path, header, rows):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", newline="", encoding="utf-8") as f:
        w = csv.writer(f, lineterminator="\n")
        w.writerow(header)
        w.writerows(rows)
    print(os.path.relpath(path, repo), len(rows), "rows")


FLAG_KEYS = {
    "None (baseline)": "none", "All": "all",
}


def flags_key(name):
    if name in FLAG_KEYS:
        return FLAG_KEYS[name]
    if name.startswith("All − "):
        return "all_minus_" + name[len("All − "):].lower()
    return "only_" + name.lower()


def profile(name):
    text = open(os.path.join(prof, name + ".md"), encoding="utf-8").read()
    d = os.path.join(out, name)
    # Header bullets: duration, ticks, world, generated.
    meta = []
    m = re.search(r"Duration: ([\d.]+) s, (\d+) send ticks \(([\d.]+)/s\)", text)
    meta += [("duration_s", m[1]), ("send_ticks", m[2]), ("send_ticks_per_s", m[3])]
    m = re.search(r"World: (\d+) chums, (\d+) altars, (\d+) craters, seed (\d+); (\d+) players; send rate (\d+)/s", text)
    meta += [("chums", m[1]), ("altars", m[2]), ("craters", m[3]), ("world_seed", m[4]), ("players", m[5]),
             ("send_rate_per_s", m[6])]
    meta.append(("generated_utc", re.search(r"Generated: (.+)", text)[1].replace(" UTC", "")))
    m = re.search(r"Objects compared: (\d+)/s; skipped as dormant: (\d+)/s", text)
    meta += [("objects_compared_per_s", m[1]), ("skipped_dormant_per_s", m[2])]
    m = re.search(r"Replication time: ([\d.]+) ms per tick for all players \(max ([\d.]+) ms for one player\)", text)
    meta += [("replication_ms_per_tick_all_players", m[1]), ("replication_ms_max_one_player", m[2])]
    meta.append(("gone_updates_per_s", re.search(r'"Gone" updates: ([\d.]+)/s', text)[1]))
    meta.append(("ip_udp_overhead_bytes_per_datagram", "28"))
    write(os.path.join(d, "summary.csv"), ["metric", "value"], meta)

    files = {
        "Per player, by replication flags": "per_player_by_flags.csv",
        "Outgoing by packet type (all players)": "outgoing_by_packet_type.csv",
        "Incoming by packet type": "incoming_by_packet_type.csv",
        "WORLD updates by object kind": "world_updates_by_kind.csv",
        "Fields in updates": "fields_in_updates.csv",
        "Heaviest objects": "heaviest_objects.csv",
    }
    for heading, header, rows in tables(text):
        header = [snake(h) for h in header]
        header = [h + "_pct" if h.startswith("share") else h for h in header]
        rows = [[clean(c) for c in r] for r in rows]
        if heading.startswith("Per player"):
            header = ["flags", "flags_name"] + header[1:]
            rows = [[flags_key(r[0])] + r for r in rows]
        write(os.path.join(d, files[heading]), header, rows)


def ablation(name, lag, loss):
    text = open(os.path.join(prof, name + ".md"), encoding="utf-8").read()
    _, header, rows = tables(text)[0]
    head = ["flags", "flags_name", "players", "measured_s", "warmup_s", "lag_ms_each_way", "loss_pct_each_way", "world_seed",
            "world_kbps_per_player", "world_vs_baseline_pct", "all_packets_kbps_per_player", "updates_per_s_per_player",
            "error_mean_m", "error_p95_m", "coverage_pct", "objects_compared_per_s", "server_ms_per_tick"]
    m = re.search(r"(\d+) players, (\d+) s measured after (\d+) s, (\d+) ms each way, ([\d.]+) % loss each way, world seed (\d+)", text)
    cond = [m[1], m[2], m[3], m[4], m[5], m[6]]
    assert int(m[4]) == lag and float(m[5]) == loss
    out_rows = []
    for r in rows:
        r = [clean(c) for c in r]
        err_mean, err_p95 = [x.strip() for x in r[5].split("/")]
        out_rows.append([flags_key(r[0]), r[0]] + cond + [r[1], r[2], r[3], r[4], err_mean, err_p95, r[6], r[7], r[8]])
    write(os.path.join(out, f"ablation_{lag}ms_{str(loss).rstrip('0').rstrip('.')}pct_loss.csv"), head, out_rows)
    return head, out_rows


profile("vps_baseline")
profile("vps_optimized")
h1, r1 = ablation("ablation", 40, 2)
h2, r2 = ablation("ablation_bad_network", 150, 5)
write(os.path.join(out, "ablation_all_conditions.csv"), h1, r1 + r2)

# Before / after on the VPS, from the two profiles above (and the per-player split of the baseline doc).
def kv(name):
    rows = list(csv.reader(open(os.path.join(out, name, "summary.csv"), encoding="utf-8")))[1:]
    return dict(rows)

def per(name):
    rows = list(csv.DictReader(open(os.path.join(out, name, "per_player_by_flags.csv"), encoding="utf-8")))
    return rows[0]

def pkt(name, t):
    for r in csv.DictReader(open(os.path.join(out, name, "outgoing_by_packet_type.csv"), encoding="utf-8")):
        if r["type"] == t:
            return r

b, a = kv("vps_baseline"), kv("vps_optimized")
pb, pa = per("vps_baseline"), per("vps_optimized")
tb, ta = pkt("vps_baseline", "Total"), pkt("vps_optimized", "Total")
wb, wa = pkt("vps_baseline", "World"), pkt("vps_optimized", "World")
rows = []
def add(metric, unit, before, after):
    before, after = float(before), float(after)
    rows.append([metric, unit, before, after, round(100 * (after - before) / before, 1) if before else ""])
add("server_out_total", "KB/s", tb["kbps"], ta["kbps"])
add("server_out_packets_total", "packets/s", tb["packets_per_s"], ta["packets_per_s"])
add("out_per_player", "KB/s", pb["out_kbps"], pa["out_kbps"])
add("world_per_player", "KB/s", pb["world_kbps"], pa["world_kbps"])
add("state_per_player", "KB/s", pb["state_kbps"], pa["state_kbps"])
add("world_packets_all_players", "packets/s", wb["packets_per_s"], wa["packets_per_s"])
add("world_packet_avg_size", "B", wb["avg_size_bytes"], wa["avg_size_bytes"])
add("object_updates_per_player", "updates/s", pb["updates_per_s"], pa["updates_per_s"])
add("objects_compared_all_players", "objects/s", b["objects_compared_per_s"], a["objects_compared_per_s"])
add("objects_skipped_dormant_all_players", "objects/s", b["skipped_dormant_per_s"], a["skipped_dormant_per_s"])
add("replication_time_per_tick", "ms", b["replication_ms_per_tick_all_players"], a["replication_ms_per_tick_all_players"])
add("replication_time_max_one_player", "ms", b["replication_ms_max_one_player"], a["replication_ms_max_one_player"])
write(os.path.join(out, "vps_before_after.csv"), ["metric", "unit", "before_none", "after_all", "change_pct"], rows)
