# IMU Connection Manager: Requirements Specification

A device-side library that finds an IMU on a serial port, keeps the connection
alive, and tells the UI when data is not live. All time and I/O are injected so
the logic can be tested without hardware, threads, or a real clock.

## 1. Background

The IMU streams 11-byte packets (header 0x55) over a virtual COM port at 9600
baud. Packet validation and stream assembly already exist in `Imu.Core`:

- `PacketValidator.IsValidChecksum(byte[] packet)` (checksum check)
- `PacketAssembler` (feeds raw bytes, raises `PacketReceived(byte[])` for each
  complete, checksum-valid 11-byte packet)

Use them as they are; do not re-implement them.

## 2. Functional requirements

### FR6: Automatic port detection
- The program must not assume a port name. It enumerates the available serial
  port names and tries them to find the one carrying IMU data.
- A port is the IMU port if a valid packet is received from it within the
  detection window (default 2 seconds) after it was opened.
- The first port that qualifies is used. If no port qualifies, the program is
  not connected.
- A port that cannot be opened, or fails while being listened to, is not the IMU port.

### FR7: Automatic reconnection
- While connected, the connection is considered lost if reading throws an
  I/O error (device removed) or if no valid packet arrives for the silence
  timeout (default 3 seconds).
- After a loss, or after a detection attempt that finds nothing, the program
  waits and then runs detection again. The wait starts at 1 second and doubles
  after each consecutive failed attempt, up to a maximum of 10 seconds.
- Once data is flowing again, normal operation resumes.

### FR8: Not-connected warning
- Whenever the program is not currently receiving data from a connected port,
  the UI must be told to show a warning. The warning is cleared when connected.
- The state of the connection must be observable at any time.

## 3. Non-functional requirements
- No threads, timers, `DateTime`, `Stopwatch`, or `Thread.Sleep`. Time enters
  only through the `now` argument of `Tick`.
- Serial resources must be released when no longer needed.
