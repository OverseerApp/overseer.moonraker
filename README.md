# Moonraker Machine Provider

## Overview

This plugin integrates [Moonraker](https://moonraker.readthedocs.io/en/latest/) based 3D printers
with Overseer, enabling real-time monitoring and control via the printer's WebSocket API.

> **Note:** This plugin is compatible with any printer running the Moonraker API, such as those
> using [Klipper](https://www.klipper3d.org/) firmware. It has been tested with printers running
> Moonraker via web interfaces like Mainsail and Fluidd.

## Configuration

The only required configuration value is the printer's IP address on your local network
(e.g., `192.168.1.100`). Once configured, the plugin automatically sets up the following:

- **WebSocket connection:** `ws://<ip>/websocket`
- **Printer interface:** `http://<ip>/`

Extruders, heaters, and webcams are automatically detected from the Moonraker API during
configuration.

## Features

- Real-time machine status monitoring via WebSocket JSON-RPC
- Temperature monitoring for the bed and all nozzle heaters
- Multi-extruder support
- Multiple webcam support with automatic detection
- Progress tracking and time estimation
- Job control (pause, resume, cancel)
