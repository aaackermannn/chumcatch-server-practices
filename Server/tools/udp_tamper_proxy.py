#!/usr/bin/env python3
"""A man in the middle for the negative test of practice 6.

Sits between one client and the server, forwards UDP both ways and flips one byte in some of the packets the
client sends. With encryption the server must drop every changed packet and log AUTH_FAIL with the sender's
address; in the clear it takes the changed data as it is.

    python udp_tamper_proxy.py --listen 9100 --server <vps>:9000 --every 5
    chumcatch-bots --host 127.0.0.1 --port 9100 --seconds 20 ...

Only the standard library; nothing is decrypted here (the proxy has no key).
"""
import argparse
import random
import select
import socket
import time

TYPES = {1: "MOVEMENT", 3: "ACK", 10: "KEY_EXCHANGE", 11: "ENCRYPTED", 20: "HELLO", 21: "WELCOME", 22: "STATE",
         23: "ROSTER", 24: "REJECT", 25: "BYE", 26: "WORLD"}


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--listen", type=int, default=9100, help="local UDP port the client connects to")
    ap.add_argument("--server", default="127.0.0.1:9000", help="host:port of the real server")
    ap.add_argument("--every", type=int, default=5, help="change every N-th client packet after the handshake (0: none)")
    ap.add_argument("--offset", type=int, default=-1, help="byte to flip (-1: a random one after the 5-byte header)")
    ap.add_argument("--seed", type=int, default=1)
    args = ap.parse_args()

    host, port = args.server.rsplit(":", 1)
    server = (socket.gethostbyname(host), int(port))
    rng = random.Random(args.seed)
    front = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    front.bind(("0.0.0.0", args.listen))
    back = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    back.bind(("0.0.0.0", 0))
    client = None
    sent = changed = 0
    started = time.time()
    print(f"proxy 0.0.0.0:{args.listen} -> {server[0]}:{server[1]}, flipping a byte in every {args.every}th client packet")

    while True:
        ready, _, _ = select.select([front, back], [], [], 1.0)
        for s in ready:
            data, addr = s.recvfrom(2048)
            if s is front:
                client = addr
                kind = TYPES.get(data[0], str(data[0]))
                sent += 1
                if args.every > 0 and data[0] != 10 and len(data) > 5 and sent % args.every == 0:
                    i = args.offset if args.offset >= 0 else rng.randrange(5, len(data))
                    data = bytearray(data)
                    data[i] ^= 0x01
                    data = bytes(data)
                    changed += 1
                    seq = data[1] | data[2] << 8
                    print(f"{time.time() - started:7.2f}s flipped byte {i} of {kind} seq={seq} ({len(data)} B)")
                back.sendto(data, server)
            elif client is not None:
                front.sendto(data, client)
        if sent and sent % 500 == 0:
            print(f"{time.time() - started:7.2f}s forwarded {sent} client packets, changed {changed}")


if __name__ == "__main__":
    main()
