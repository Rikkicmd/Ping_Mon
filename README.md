# Ping Monitor

A small Windows program that pings a list of devices, graphs the replies and counts the dropped pings for each one.

Created by Rikki Keene ([Rikkicmd](https://github.com/Rikkicmd)).

## Features

- Add devices by IP address or host name, with an optional label
- Ping constantly (every second) or at an interval you choose, in seconds, minutes or hours
- A graph for each device: reply times as a blue line, dropped pings as red bars
- A tally for each device: dropped, percentage lost, sent, received, and last, average, minimum and maximum reply times
- Start, stop and reset devices individually or all together
- Export every ping to CSV
- Remembers your device list and settings

## Running it

Download `PingMonitor.exe` and double-click it. It is designed for Windows 10 and 11, with no installation or admin rights needed.

The program is not signed, so Windows may show a "protected your PC" message. Click **More info**, then **Run anyway**.

## Using it

1. Type an IP address or host name and press **Add**. Separate several with commas.
2. Choose **Constant** or **Every** and set the interval. This applies to all devices.
3. Hover over a graph to see the time and result of any ping.

Ping history is not kept when the program closes, so use **Export CSV** first if you need it. When you reopen it, press **Start all**.

Some devices and firewalls block pings, so 100% dropped does not always mean a device is offline.

## Building from source

Run `build.cmd`. It uses the C# compiler included with Windows, so nothing else is needed.

The device list and settings are stored in `%APPDATA%\PingMonitor\settings.txt`.

## Licence

MIT. See [LICENSE](LICENSE). Copyright © 2026 Rikki Keene.
