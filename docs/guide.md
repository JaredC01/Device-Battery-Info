# User guide

Everything Device Battery Info can do, in detail. For a quick start, see the [README](../README.md).

- [Widgets](#widgets)
- [Variables, events and the refresh action](#variables-events-and-the-refresh-action)
- [Macro Deck's Battery widget and other plugins' devices](#macro-decks-battery-widget-and-other-plugins-devices)
- [Adding and editing devices](#adding-and-editing-devices)
- [How each kind of device is read](#how-each-kind-of-device-is-read)
- [Platforms](#platforms)

## Widgets

There are two widgets, each with a config form to choose which devices it shows and what it displays
(level ring or bar, percentage, charging indicator, time to full, battery trend, low-battery threshold):

- **Battery panel** shows several devices at once, as a grid of rings that arranges itself to the
  widget's size (optionally with names), or as a list of rows with bars aligned to the top, centre or
  bottom.
- **Battery tile** shows a single device as one large ring, with name, level and state beside it on a
  wide tile. A short press refreshes the levels unless you give the widget a Short Press action of your
  own; actions on other triggers (such as a long press) run alongside it like on any other widget.

Widgets update live between polls. A device that cannot be read right now is shown in grey.

### Icons

Each device is drawn with an icon for its kind and a coloured ring, with a bolt in the ring's gap while
it charges. For adb, KDE Connect and Bluetooth devices you pick the icon when adding the device (phone, tablet, VR
headset, speaker and more). On a widget's **Icons** tab you can replace the icon of any device it shows
with one from your Macro Deck icon packs, including packs of your own images. It is drawn in its own
colours unless you set an **icon colour** on the same tab, which recolours every device icon of the
widget. From Macro Deck 3.1 on, the **Set Icon Color** action changes it from a script or another
button.

### Colours

The colour scheme is a widget setting: by level with cyan while charging (the default), by level only,
green only, by device type, a smooth gradient, or one custom colour of your choice (for a black and
white board, say). The custom colour is the widget's accent colour, so Macro Deck's
**Set Accent Color** action can change it from a script or another button, just as Set Background Color
and Set Label Color change the background and text.

The level schemes have a colour threshold bar where you move, recolour, add and remove the colour bands
(by default red up to the low-battery threshold, then orange, yellow and green). In the other schemes a
level at or below the low-battery threshold is red, even while charging; only the custom colour lets you
switch that off.

### Battery trend

The battery trend is shown as a signed change over the window it covers, for example `-13%/1h` while
discharging or `+28%/30m` while charging. It needs a couple of minutes of history and starts over
whenever the plugin restarts.

## Variables, events and the refresh action

**Variables** for every device you add: `battery_<device>_percent`, `_status`, `_charging`, `_online`,
`_time_to_full`, `_trend` and `_trend_rate`. Macro Deck's variable list shows them in one folder per
device, and its search box finds them across devices by name and device name (`phone percent`, say).

**Events** you can use in flows: `charging-started`, `charging-stopped` and `battery-low`.

**A "Refresh battery levels" action** forces an immediate poll.

## Macro Deck's Battery widget and other plugins' devices

**Macro Deck's own Battery widget** (Macro Deck 3.0.0-beta.17 and later) lists every device you add here
too, and Macro Deck creates its own battery variables for each of them. Those sit beside this plugin's
variables, which stay unchanged. A device you are not reaching right now stays listed with its last
level and shows as disconnected; deleting the device removes it. Macro Deck lets every installed plugin
read these devices (name, kind and level).

**Devices from other plugins** work the other way round: the widgets' device list also offers every
device another plugin or Macro Deck itself reports to Macro Deck (for example the phones of the built-in
ADB integration), shown as "device - plugin". They appear in the widgets only, with their level,
charging state and connection; they get no variables or events from this plugin and no battery trend. A
widget with no devices picked still shows only this plugin's devices.

## Adding and editing devices

Devices are managed in the plugin's settings in Macro Deck. Add one entry per device:

1. Pick a category: **This computer**, **Android phone** (over adb), **Bluetooth device**,
   **KDE Connect device** or **Other devices**.
2. Fill in the one thing that category needs, from a list where it can be discovered: a device name for
   Bluetooth, a phone for adb (each list shows the device's current battery level), a device on the
   network for KDE Connect, which then pairs (see [KDE Connect devices](#kde-connect-devices)). For
   **Other devices**, pick a brand and a model from the catalog; nothing more is needed, the plugin
   already knows how to reach it.
3. Name the device.

Editing an existing entry pre-fills its fields. There is no default device: a fresh install shows
nothing until you add one, and the widgets say so until then.

The list of models under **Other devices** is always the exact list of supported models; if it and the
README's table ever disagree, the list in the plugin is right. Some of these devices need more than one
physical unit to be told apart (two identical mice, say). How that is handled depends on the device type
and is documented in [Adding a device](adding-a-device.md).

## How each kind of device is read

| Source                 | Platform | How it reads                             | Percent | Charging |
| ---------------------- | -------- | ---------------------------------------- | ------- | -------- |
| This computer / laptop | Windows  | Win32 `GetSystemPowerStatus`             | yes     | yes      |
| This computer / laptop | macOS    | `pmset -g batt`                          | yes     | yes      |
| This computer / laptop | Linux    | `/sys/class/power_supply`                | yes     | yes      |
| Android phone          | all      | Macro Deck's own adb connection          | yes     | yes      |
| KDE Connect device     | all      | the KDE Connect app, over Wi-Fi          | yes     | yes      |
| Bluetooth audio device | Windows  | PnP battery property via cfgmgr32        | yes     | inferred |
| Bluetooth device       | macOS    | `system_profiler` plus `pmset -g accps`  | yes     | inferred |
| Bluetooth device       | Linux    | BlueZ's `Battery1` over D-Bus (`busctl`) | yes     | inferred |
| Other devices          | all      | HID, straight from the device            | yes     | yes      |

### This computer

On macOS, a Mac that is held below full on AC by Optimized Battery Charging reports its level with an
unknown charging state, since it is neither charging nor discharging.

On Linux the computer's batteries are read from the kernel, and a laptop with two batteries reports them
as one level. A battery held below full by a charge threshold reports an unknown charging state, like a
Mac on Optimized Battery Charging.

### Android phones

An Android phone is read through Macro Deck's own adb connection, so there is no adb to install or
point the plugin at. Turn on **Settings > ADB** and **Allow plugins to use ADB** in Macro Deck; until
then the phone list stays empty and the phone reads as unavailable. The list shows every phone Macro
Deck's adb sees; one marked as needing authorization needs the USB debugging prompt accepted on the
phone. A phone that is not attached yet can be entered by hand: a USB phone by its serial, a wireless one
by `host:port`, which the plugin connects to on its own (Android 11+ needs the phone paired first).

Android phones do not report their battery over Bluetooth, so add them as **Android phone (adb)**, not
as a Bluetooth device.

### KDE Connect devices

A KDE Connect device is any phone, tablet or computer running the [KDE Connect](https://kdeconnect.kde.org/)
app (an Android phone, say, or a Linux laptop) on the same network as Macro Deck. The plugin talks to the
app itself and pairs with it as a device named after the computer (for example
"Macro Deck - DESKTOP-1234"), so nothing needs to be installed on the computer, and a KDE Connect desktop
app that is already running there does not get in the way. The device pushes every change of its level
and charging state, so a reading is never older than the last change. When the connection drops, the
plugin reconnects on its own and keeps showing the last value for up to five minutes. The plugin remembers the address the device last answered at and calls it there first, because a locked
Android phone no longer answers the network search; give the phone a fixed IP address in the router if
it often gets a new one. The connection is outbound only
and the device is found by mDNS, which on Windows goes through the system's own DNS client, so no
firewall rule is needed there. If the device's battery saver stops the KDE Connect app in the
background, exempt the app.

The device is picked from the devices that have the KDE Connect app open on the same network. After you
pick it, the plugin sends a pairing request: accept it in the KDE Connect app on the device and check
that it shows the same code as the setup step, then select **Continue**. A device that is not listed can
be entered by its IP address under the advanced options; it is then always reached at that address
instead of being looked up. If the device is unpaired from Macro Deck later, edit the entry and pair it
again.

The Windows KDE Connect desktop app does not send its battery, so a Windows computer listed there never
gets a reading. A KDE Connect app on Macro Deck's own computer is not listed, since **This computer**
already covers it.

An iPhone or iPad is better added as a Bluetooth device. iOS pauses the KDE Connect app as soon as it
leaves the screen, so over KDE Connect the level only stays current while the app is open, and iOS gives
it only in steps of 5%.

### Bluetooth devices

A Bluetooth device is found by the name the operating system shows for it. An entry that is moved from
one operating system to another keeps working only if that name is the same on both, so rename it in the
entry otherwise.

Bluetooth reports only a level, never whether the device charges. So a level that rises by at least 2
points within 15 minutes counts as charging, everywhere: the widgets, the `charging` and `status`
variables and the charging events. It ends as soon as the level drops, or after 30 minutes without a
rise. A device that reports in 10 % steps shows charging after its first step up, so the indicator can
lag the charger by one step. The same applies to any source that reports a level with an unknown
charging state.

On macOS a Bluetooth device reports one level: its main battery, or the lower of the left and right
earbud (the case is ignored). Connected devices that `system_profiler` lists without a battery, such as
many Logitech mice, get their level from `pmset -g accps`, which is where macOS itself reads accessory
batteries. Only devices that are connected right now are read, because macOS keeps a stale level for
devices that are not.

On Linux a Bluetooth device reports the level BlueZ publishes for it: Bluetooth LE devices with a battery
service do so on their own, headsets usually through PipeWire. Only connected devices are listed, by the
name the desktop shows for them.

### Other devices

These are read straight from the device as HID, through their dongle, receiver or cable. The
[README](../README.md#other-devices) lists every model with its quirks.

## Platforms

The plugin ships for **Windows x64**, **macOS on Apple silicon** and **Linux x64**. Intel Macs are not
supported.

### macOS

The Bluetooth source relies on the `device_connected` layout of `system_profiler`, which macOS 12 and
later are expected to produce (checked on macOS 27). A connected device with a battery in
`system_profiler` itself, such as earbuds, has not been seen on real hardware; a Logitech MX Master 3S
was read through `pmset -g accps`.

USB HID devices (the Other devices models) are read through IOKit directly, with the same protocols as
on Windows, so a device behind a dock or a cascade of hubs is found too. That was checked with a Razer
Basilisk V3 Pro (cable and dongle) and a Logitech G Pro X Wireless headset. macOS can ask for
**Input Monitoring** before an application may open some HID interfaces; if a device stays unavailable,
allow Macro Deck under **System Settings > Privacy & Security > Input Monitoring**. The Logitech mice
have not been tried on macOS.

### Linux

The plugin needs a systemd-based distribution (it calls `busctl` for Bluetooth) and, for the USB HID
devices, read and write access to their `/dev/hidraw*` nodes, which only root has by default. A one-time
udev rule grants that; [Linux setup](linux-setup.md) has the commands. Until it is installed, Macro Deck
shows a problem on the plugin naming the device and pointing to that guide. This was checked with a
Razer DeathAdder V3 Pro (dongle and cable); the other models have not been tried on Linux yet.
