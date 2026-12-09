# Kinect Controller

Control your PC and room with gestures seen by a Kinect v2: throw your headphones at the TV to move the
sound there, point at a lamp and snap your fingers to switch it.

## Run it

Double-click `run.cmd` (it builds on first use). `run.cmd --demo` starts it with a simulated person and
sample gestures, and never touches real devices.

Needs: Windows, the Kinect for Windows SDK or Runtime 2.0, and the .NET 8 SDK.

## Setting it up

1. **Targets** - add the things you point or throw at (TV, lamp, desk). Press Add, walk to where you
   normally are, point at the real object and hold still until the double beep. Do it again from a second
   spot so the app can work out where the object actually is.
2. **Gestures** - add a gesture and press Record. Walk into view during the countdown, then after each
   beep do the gesture and freeze at the end. Five demonstrations is a good start; record some from each
   place and posture you will really use (sitting, standing).
3. **Rules** - connect them: *when I do [gesture] aimed at [target]* or *when I point at [target] and
   snap*, *then* change Voicemeeter, switch a Hue light, press a key, open a program or call a web address.
4. **Settings** - pair the Hue Bridge (press its button, click Pair) and set snap loudness from your own
   snaps.

If a gesture fires when it should not, click "Not that gesture?" under it in the Activity list: the app
learns to ignore that movement. If it misses you, slide the gesture towards "forgiving" or record more.

The Gestures screen says what each gesture watches ("your left arm"), highlights those limbs on the
figure, and marks any demonstration that does not match the others. Accuracy comes mostly from the
demonstrations agreeing with each other: do the movement the same way each time and hold still at the
end until the beep. Saved recordings can be re-analysed offline, which is the best starting point for
any accuracy work: they show what the sensor really reports, which is messier than the simulator.

## How it works

- `src/KinectController.Core` - everything that does not need a sensor or a window:
  - `Recognition/` - pose features (joint positions relative to the chest or hips, in the body's own
    axes and in real metres, so it does not matter where you stand or which way you face), the trainer,
    a streaming dynamic-time-warping matcher that finds a taught gesture anywhere in the live stream at
    half to double speed, the pointing tracker, and the finger-snap detector.
  - The trainer (`GestureTrainer.cs`) decides from the demonstrations what a gesture is made of: which
    limbs carry it (the rest of the body is never compared), whether it was shown on both sides, which
    takes are the odd ones out, how much each joint can be trusted, and how strict the match should be.
  - `Engine.cs` - feeds frames and audio through recognition, matches results to rules, runs actions.
  - `Actions/` - Voicemeeter (Remote API), Philips Hue (local bridge API v2), key presses, programs, HTTP.
  - `Simulation/` - a synthetic skeleton used by the tests and demo mode.
- `src/KinectController` - the WPF app: Kinect input, the screens, tray icon, sounds.
- `tests/KinectController.Tests` - `dotnet test` drives the whole engine with synthetic people and audio.

Your gestures, targets and rules are saved in `%AppData%\KinectController`.

`KinectController.exe --demo --screenshots <folder>` renders every screen, overlay and dialog to PNG files,
which is a quick way to check the layout after changing the UI.

## Good to know

- The Kinect's emitters stay on while the app runs. Closing the window keeps it running near the clock;
  use the tray icon to pause or exit.
- Targets are positions relative to the Kinect. If you move the sensor, redo the pointing samples.
- Only one person is followed at a time: whoever was in view first, otherwise the closest.
