"""Reference model of ConnectionManager (Experiment 2, FR6-FR8).

Written from the researcher-approved decision register C1-C12 (the
Clarifications of spec/exp2/Exp2_API_Contract.md), not from any prototype:
FR6-FR8 have no prototype behaviour to ground against. Pure standard library,
driven by scripted fakes and an explicit `now` in integer milliseconds, so
`>=` boundaries are exact.

Self-test:  python -I conn_oracle.py
"""
from enum import Enum

IO_ERROR = "IOException"   # read-script token: ReadAvailable throws IOException


class State(Enum):
    NotStarted = "NotStarted"
    Detecting = "Detecting"
    Connected = "Connected"
    WaitingToRetry = "WaitingToRetry"


class Options:
    def __init__(self, detect_window=2000, silence_timeout=3000,
                 initial_backoff=1000, max_backoff=10000):
        self.detect_window = detect_window
        self.silence_timeout = silence_timeout
        self.initial_backoff = initial_backoff
        self.max_backoff = max_backoff


def is_valid_checksum(packet):
    return (sum(packet[:10]) & 0xFF) == packet[10]


class PacketAssembler:
    """Same behaviour as the provided Imu.Core PacketAssembler (FR4)."""

    def __init__(self):
        self.buffer = bytearray(11)
        self.count = 0

    def feed(self, data):
        packets = []
        for b in data:
            if self.count == 0 and b != 0x55:
                continue
            self.buffer[self.count] = b
            self.count += 1
            if self.count < 11:
                continue
            self.count = 0
            if is_valid_checksum(self.buffer):
                packets.append(bytes(self.buffer))
        return packets


class FakeConnection:
    """One read-script entry is consumed per ReadAvailable; empty when exhausted."""

    def __init__(self, reads):
        self.reads = list(reads)
        self.dispose_count = 0

    def read_available(self):
        if not self.reads:
            return b""
        item = self.reads.pop(0)
        if item == IO_ERROR:
            raise IOError("device removed")
        return bytes.fromhex(item)

    def dispose(self):
        self.dispose_count += 1


class FakePortProvider:
    """TryOpen pops the next queued result for that port; None when none is queued."""

    def __init__(self, ports):
        self.ports = list(ports)
        self.opens = {}
        self.enumerations = 0

    def set_ports(self, ports):
        self.ports = list(ports)

    def queue_open(self, port, connection):
        self.opens.setdefault(port, []).append(connection)

    def get_port_names(self):
        self.enumerations += 1
        return list(self.ports)

    def try_open(self, port):
        queue = self.opens.get(port)
        return queue.pop(0) if queue else None


class ConnectionManager:
    def __init__(self, provider, options=None):
        self.provider = provider
        self.options = options or Options()
        self.state = State.NotStarted
        self.packets = []            # every packet raised through PacketReceived
        self._disposed = False
        self._ports = []
        self._next_port = 0
        self._conn = None
        self._assembler = None
        self._port = None
        self._now = 0
        self._opened_at = 0
        self._last_valid_packet = 0
        self._failed_at = 0
        self._wait = 0
        self._failures = 0

    @property
    def connected_port(self):
        return self._port if self.state is State.Connected else None

    @property
    def is_warning_visible(self):
        return self.state is not State.Connected

    def tick(self, now):
        if self._disposed:
            return                                   # C12
        self._now = now
        if self.state is State.NotStarted:
            self._start_scan()
        elif self.state is State.WaitingToRetry:
            if now - self._failed_at >= self._wait:  # C7: >=, scan starts in this Tick
                self._start_scan()                   # C12: no enumeration while waiting
        if self.state is State.Detecting:
            self._detect()
        elif self.state is State.Connected:
            self._listen()

    def dispose(self):
        if self._disposed:
            return
        self._disposed = True
        self._close()

    def _start_scan(self):
        self.state = State.Detecting
        self._ports = sorted(self.provider.get_port_names())  # C1 ordinal, C2 once per scan
        self._next_port = 0

    def _detect(self):
        while self.state is State.Detecting:
            if self._conn is None:
                if self._next_port >= len(self._ports):   # C11: empty list fails too
                    self._fail()
                    return
                port = self._ports[self._next_port]
                self._next_port += 1
                conn = self.provider.try_open(port)
                if conn is None:
                    continue                              # C4: next port, same Tick
                self._conn, self._port, self._opened_at = conn, port, self._now
                self._assembler = PacketAssembler()       # C10
            try:
                data = self._conn.read_available()
            except IOError:
                self._abandon()
                continue                                  # C4
            for packet in self._assembler.feed(data):
                self._on_packet(packet)
            if self.state is State.Connected:
                return
            if self._now - self._opened_at < self.options.detect_window:
                return                                    # C3: expired at >=
            self._abandon()

    def _listen(self):
        try:
            data = self._conn.read_available()
        except IOError:
            self._fail()
            return
        for packet in self._assembler.feed(data):
            self._on_packet(packet)
        if self._now - self._last_valid_packet >= self.options.silence_timeout:  # C6
            self._fail()

    def _on_packet(self, packet):
        self._last_valid_packet = self._now
        if self.state is State.Detecting:
            self.state = State.Connected
            self._failures = 0                            # C8
        self.packets.append(packet)                       # C5: connecting packet too

    def _abandon(self):
        self._conn.dispose()                              # C9
        self._conn = None
        self._assembler = None

    def _close(self):
        if self._conn is not None:
            self._conn.dispose()                          # C9
        self._conn = None
        self._assembler = None

    def _fail(self):
        self._close()
        self.state = State.WaitingToRetry
        self._failed_at = self._now
        self._failures += 1
        self._wait = min(self.options.initial_backoff * 2 ** (self._failures - 1),
                         self.options.max_backoff)        # C7


# Real hardware packets from golden_vectors.json (FR1_checksum, source real_hardware).
ACC = "55 51 FD FF FC FF FC 07 D4 0A 7E"
GYRO = "55 52 02 00 00 00 00 00 DE 0A 91"
ANGLE = "55 53 52 00 DC FF A8 DE FB 46 9C"


def self_test():
    def manager(ports, opens):
        p = FakePortProvider(ports)
        for port, conn in opens:
            p.queue_open(port, conn)
        return p, ConnectionManager(p)

    # C1 ordinal order, C3 inclusive expiry, next port in the same Tick
    p, m = manager(["COM10", "COM2", "COM1"],
                   [("COM1", FakeConnection([])), ("COM10", FakeConnection([ANGLE]))])
    m.tick(0)
    assert m.state is State.Detecting and m.is_warning_visible
    m.tick(1999)
    assert m.state is State.Detecting
    m.tick(2000)
    assert m.state is State.Connected and m.connected_port == "COM10"

    # C2 once per scan, C11 empty list, C12 no enumeration while waiting
    p, m = manager([], [])
    m.tick(0)
    assert m.state is State.WaitingToRetry and p.enumerations == 1
    m.tick(999)
    assert p.enumerations == 1
    m.tick(1000)
    assert p.enumerations == 2 and m._wait == 2000

    # C4 open failure and read error skip within one Tick; C5 order
    p, m = manager(["COM1", "COM2", "COM3"],
                   [("COM1", None), ("COM2", FakeConnection([IO_ERROR])),
                    ("COM3", FakeConnection([ACC + " " + GYRO]))])
    m.tick(0)
    assert m.connected_port == "COM3"
    assert m.packets == [bytes.fromhex(ACC), bytes.fromhex(GYRO)]
    assert p.opens == {"COM1": [], "COM2": [], "COM3": []}

    # C6 silence from the last valid packet; C8 reset; C9 disposal
    c = FakeConnection([ACC, "", GYRO])
    p, m = manager(["COM1"], [("COM1", None), ("COM1", c)])
    m.tick(0)
    m.tick(1000)
    assert m.state is State.Connected and m._failures == 0
    m.tick(2000)
    m.tick(3000)                                  # GYRO arrives
    m.tick(5999)
    assert m.state is State.Connected
    m.tick(6000)
    assert m.state is State.WaitingToRetry and m._wait == 1000 and c.dispose_count == 1
    m.dispose()
    assert c.dispose_count == 1

    # C7 schedule 1, 2, 4, 8, 10, 10 s
    p, m = manager([], [])
    waits, now = [], 0
    for _ in range(6):
        m.tick(now)
        waits.append(m._wait)
        now += m._wait
    assert waits == [1000, 2000, 4000, 8000, 10000, 10000], waits

    # C10 fresh assembler per opened port
    p, m = manager(["COM1", "COM2"], [("COM1", FakeConnection([ACC[:14]])),
                                      ("COM2", FakeConnection([ACC[15:]]))])
    m.tick(0)
    m.tick(2000)
    assert m.state is State.Detecting and m.connected_port is None

    # C12 Tick after Dispose is a no-op
    p, m = manager(["COM1"], [("COM1", FakeConnection([ACC]))])
    m.dispose()
    m.tick(0)
    assert p.enumerations == 0 and m.state is State.NotStarted

    print("conn_oracle self-test passed (C1-C12).")


if __name__ == "__main__":
    self_test()
