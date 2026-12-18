# Device Battery Info

<a href="https://macro-deck.app/store/com.pyflat.device-battery-info">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://assets.macro-deck.app/branding/Open%20in%20the%20Macro%20Deck%20Store%20Badge%20Dark.png">
    <img alt="Open in the Macro Deck Store" src="https://assets.macro-deck.app/branding/Open%20in%20the%20Macro%20Deck%20Store%20Badge%20Light.png" height="56">
  </picture>
</a>

See the battery of your computer, your phone, your Bluetooth devices and many gaming mice,
keyboards and headsets right on your [Macro Deck 3](https://macro-deck.app/) deck.

- **Two widgets:** the **Battery panel** shows several devices at once, the **Battery tile** shows one
  device large. Colours, icons and what each widget shows are up to you.
- **Variables and events** for every device: put the level, the charging state or the time to full on
  any button, and react when charging starts or stops or a battery runs low.
- Runs on **Windows**, **macOS** (Apple silicon) and **Linux**.

## Getting started

1. Install **Device Battery Info** from the Macro Deck Store.
2. Open the plugin's settings in Macro Deck and add a device. Pick its type, then pick the device from
   the list:
   - **This computer**: the battery of the computer Macro Deck runs on.
   - **Android phone (adb)**: a phone connected through Macro Deck's ADB, see
     [Android phones](#android-phones).
   - **Bluetooth device**: headphones, earbuds, a mouse, a controller and so on.
   - **KDE Connect device**: a phone, tablet or computer running the KDE Connect app, see
     [KDE Connect](#kde-connect).
   - **Other devices**: one of the [models listed below](#other-devices), connected by dongle or cable.
3. Put a **Battery panel** or **Battery tile** on your deck and choose its devices in the widget's
   settings.

Add one entry per device. You can edit an entry later.

## Supported devices

| Device           | Windows | macOS | Linux | What you get                                           |
| ---------------- | ------- | ----- | ----- | ------------------------------------------------------ |
| This computer    | yes     | yes   | yes   | Level and charging state of a laptop's battery         |
| Android phone    | yes     | yes   | yes   | Level and charging state, through Macro Deck's ADB     |
| Bluetooth device | yes     | yes   | yes   | Level; charging is shown once the level starts to rise |
| KDE Connect      | yes     | yes   | yes   | Level and charging state from the KDE Connect app      |

### Other devices

These exact models have been tested on real hardware. A model that is not listed does not work, even
if it is the same brand.

| Brand       | Model                        | Type       | Connection        | Notes                                                                      |
| ----------- | ---------------------------- | ---------- | ----------------- | -------------------------------------------------------------------------- |
| Razer       | DeathAdder V3 Pro            | Mouse      | Dongle or cable   |                                                                            |
| Razer       | Basilisk V3 Pro              | Mouse      | Dongle or cable   |                                                                            |
| Razer       | Viper V2 Pro                 | Mouse      | Dongle or cable   |                                                                            |
| Razer       | Viper V3 Pro SE              | Mouse      | Dongle or cable   |                                                                            |
| Razer       | Basilisk X HyperSpeed        | Mouse      | 2.4G dongle       | AA cell: the level is an estimate and it never charges.                    |
| Razer       | Basilisk Ultimate            | Mouse      | Dock or cable     |                                                                            |
| Logitech    | G502 Lightspeed              | Mouse      | Receiver or cable | The level is an estimate. No level while charging.                         |
| Logitech    | G Pro X Superlight 2         | Mouse      | Receiver or cable |                                                                            |
| Logitech    | G502 X PLUS                  | Mouse      | Receiver or cable |                                                                            |
| Logitech    | G915                         | Keyboard   | Receiver or cable | The level is an estimate. No level while charging.                         |
| Logitech    | G Pro X Wireless             | Headset    | Dongle            | The level is an estimate. Nothing while the headset is off.                |
| Logitech    | G Pro X 2 Lightspeed         | Headset    | Dongle            | Nothing while the headset is off.                                          |
| Corsair     | VOID PRO Wireless            | Headset    | Dongle            | Nothing while the headset is off.                                          |
| Rapoo       | VT3 PRO                      | Mouse      | Dongle or cable   | On the cable the level updates only now and then. No level while charging. |
| Rapoo       | MT760                        | Mouse      | Dongle            |                                                                            |
| AULA        | F75                          | Keyboard   | 2.4G receiver     | Only "charging" while the cable is in. Not read in wired mode.             |
| Sony        | DualSense                    | Controller | USB or Bluetooth  | Steps of 10%.                                                              |
| MCHOSE      | V9 Pro                       | Headset    | Dongle            | Steps of 10%. Only "charging" while charging. Nothing while off.           |
| SteelSeries | Rival 3 Wireless             | Mouse      | 2.4G dongle       | AAA cells: the level is an estimate, rechargeables read low.               |
| ASUS        | ROG Strix Impact II Wireless | Mouse      | Dongle or cable   | Steps of 25%. Only "charging" while the cable is in. Nothing while asleep. |
| Keychron    | G6 HE 8K                     | Mouse      | 2.4G receiver     | Swappable battery (never charges over cable). Passive listener: restores the last known level dimmed on restart until the next wake, reconnect or level change (shows `--` before the first reading); nothing while asleep. |
| Keychron    | G3                           | Mouse      | Receiver or cable | Passive listener: restores the last known level dimmed on restart until the next wake, reconnect or level change (shows `--` before the first reading); nothing while asleep. Wired charging updates every 10 s (level reads lower while charging). |

Own a device that is not listed?
[Adding it](https://github.com/PyFlat/Device-Battery-Info/blob/main/docs/adding-a-device.md) is often a
single line of code, as long as you can test it on the real device.

## Android phones

The plugin reads a phone through Macro Deck's own ADB, so there is nothing else to install. In Macro
Deck, turn on **Settings > ADB** and **Allow plugins to use ADB**, then connect the phone by USB or
wireless debugging. If the phone is marked as needing authorization, accept the USB debugging prompt on
the phone.

## KDE Connect

Any phone, tablet or computer with the [KDE Connect](https://kdeconnect.kde.org/) app open on the same
network as Macro Deck can be added, with nothing to install on the computer. Pick the device from the
list, then accept the pairing request in the KDE Connect app and check that it shows the same code as
Macro Deck before you select **Continue**. A device that is not listed can be entered by its IP address
under the advanced options.

The plugin talks to the device directly and only inside your network: it finds it by mDNS and connects
to it over TLS on port 1716. The device learns this computer's name, which the KDE Connect app shows as
"Macro Deck - <computer name>". The pairing key stays in Macro Deck's encrypted settings.

For an iPhone or iPad, add it as a **Bluetooth device** instead: iOS pauses the KDE Connect app as soon
as it leaves the screen, so the level would only stay current while the app is open.

## Problems?

- **An Android phone added as a Bluetooth device shows no level.** Android phones don't send their
  battery over Bluetooth. Add the phone as **Android phone (adb)** instead.
- **The phone list is empty.** Turn on ADB for plugins in Macro Deck, see
  [Android phones](#android-phones).
- **Linux shows "Linux needs a one-time permission to read a device".** The USB devices under Other
  devices need a one-time udev rule;
  [Linux setup](https://github.com/PyFlat/Device-Battery-Info/blob/main/docs/linux-setup.md) has the
  commands.
- **macOS: a device from Other devices stays unavailable.** Allow Macro Deck under
  **System Settings > Privacy & Security > Input Monitoring**.
- **A KDE Connect device stops updating.** Exempt the KDE Connect app from the device's battery saver.
  If you unpaired Macro Deck in the app, edit the entry in Macro Deck and pair it again.
- **A Bluetooth device shows "charging" late.** Bluetooth only reports a level, so charging is shown
  once the level rises, which can take a few minutes.
- **A device is greyed out.** The plugin cannot read it right now. Some devices report nothing while
  they are off, asleep or charging; the notes above list them.

Still stuck? [Open an issue](https://github.com/PyFlat/Device-Battery-Info/issues) with your device and
operating system.

## More

- [User guide](https://github.com/PyFlat/Device-Battery-Info/blob/main/docs/guide.md): every widget
  option, all variables and events, and how each kind of device is read on each system
- [Contributing](https://github.com/PyFlat/Device-Battery-Info/blob/main/CONTRIBUTING.md) and
  [development](https://github.com/PyFlat/Device-Battery-Info/blob/main/docs/development.md): building
  the plugin and adding a device

MIT licensed, see [LICENSE](https://github.com/PyFlat/Device-Battery-Info/blob/main/LICENSE).
