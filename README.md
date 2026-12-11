# Kinect Controller

Control your PC and room with gestures seen by a Kinect (v2, or v1 / Xbox 360): throw your headphones at the
TV to move the sound there, point at a lamp and snap your fingers to switch it.

## Run it

Double-click `run.cmd` (it builds on first use). `run.cmd --demo` starts it with a simulated person and
sample gestures, and never touches real devices.

Needs: Windows, the .NET 8 SDK, and the software for your Kinect:

- **Kinect v2** (Kinect for Xbox One / Kinect for Windows v2): the Kinect for Windows SDK 2.0 (or Runtime 2.0).
- **Kinect v1** (Kinect for Xbox 360 / Kinect for Windows v1): the Kinect for Windows SDK 1.8. A Kinect for
  Xbox 360 needs the full SDK, not just the runtime, and its power/USB adapter.

The app uses whichever Kinect is plugged in (the v2 if both are). Kinect v2 support is built in when its SDK
is installed at build time; Kinect v1 support needs nothing at build time and finds the SDK 1.8 when it runs.

## Setting it up

1. **Targets** - add the things you point or throw at (TV, lamp, desk). Press Add, walk to where you
   normally are, point at the real object and hold still until the double beep. Do it again from a second
   spot so the app can work out where the object actually is.
2. **Gestures** - add a gesture and press Record. Walk into view during the countdown, then after each
   beep do the gesture and freeze at the end. Five demonstrations is a good start; record some from each
   place and posture you will really use (sitting, standing).
3. **Rules** - connect them: *when I do [gesture] aimed at [target]* or *when I point at [target] and
   snap*, *then* change Voicemeeter, switch a Hue light, press a key, open a program or call a web address.
   A Voicemeeter action is set with buttons laid out like Voicemeeter's own strips: for each input, switch
   its outputs (A1, A2... B3) and its mute on, off or flip them, mute outputs, and restart the audio engine.
   "Fill in how Voicemeeter is set now" copies the current routing, so the action puts it back that way.
4. **Settings** - pair the Hue Bridge (press its button, click Pair) and set snap loudness from your own
   snaps.

If a gesture fires when it should not, click "Not that gesture?" under it in the Activity list: the app
learns to ignore that movement. If it misses you, slide the gesture towards "forgiving" or record more.

The Gestures screen says what each gesture watches ("your left arm"), highlights those limbs on the
figure, and marks any demonstration that does not match the others. Accuracy comes mostly from the
demonstrations agreeing with each other: do the movement the same way each time and hold still at the
end until the beep. Saved recordings can be re-analysed offline, which is the best starting point for
any accuracy work: they show what the sensor really reports, which is messier than the simulator.

## Volume and scrubbing with your hand

Switch on the hand slider on the **Audio** screen. Hold one hand out in front of your chest, open and flat
with the elbow bent, and keep it still until it ticks (half a second). Then:

- move it **up or down** to change the volume, like a fader (40 cm of movement goes from silent to full);
- or move it **left and right** to move through the song or video (to your right is later; 10 cm is 15 s).

The first way you move decides which one, until you let go: close your hand, drop it, or pull it back. A
small level display appears at the bottom of the screen while you hold it, even when the window is closed to
the tray. Every distance and the hold time can be changed on the Audio screen.

- The volume can be Windows' own and/or any Voicemeeter strip or bus faders: tick as many as you like, for
  example all three of Voicemeeter's virtual inputs. They move together, each from its own level, so the
  balance between them stays as it was. When Windows plays into Voicemeeter, the virtual input faders change
  the volume whichever output the sound is routed to.
- Moving through a song works with whatever shows in Windows' media controls (the panel that appears with
  the volume keys): Spotify, YouTube in a browser, the Media Player app. Players that do not allow it (live
  radio, say) are named in the Activity list.
- While the slider is held, gestures and pointing rules wait. A hand pointing at a target, a straight arm
  (the end of a throw or a push) and the second after a gesture never take hold of it.
- With a Kinect v1, which cannot see an open hand, raise your hand to chest height and hold it still for a
  second to take hold, and drop it to let go.

## How it works

- `src/KinectController.Core` - everything that does not need a sensor or a window:
  - `Recognition/` - pose features (joint positions relative to the chest or hips, in the body's own
    axes and in real metres, so it does not matter where you stand or which way you face), the trainer,
    a streaming dynamic-time-warping matcher that finds a taught gesture anywhere in the live stream at
    half to double speed, the pointing tracker, the finger-snap detector, and the hand slider
    (`HandSlider.cs`).
  - The trainer (`GestureTrainer.cs`) decides from the demonstrations what a gesture is made of: which
    limbs carry it (the rest of the body is never compared), whether it was shown on both sides, which
    takes are the odd ones out, how much each joint can be trusted, and how strict the match should be.
  - `Engine.cs` - feeds frames and audio through recognition, matches results to rules, runs actions.
  - `Actions/` - Voicemeeter (Remote API), Philips Hue (local bridge API v2), key presses, programs, HTTP,
    and `MediaControl.cs`, which turns the hand slider into volume changes (Windows Core Audio and/or
    Voicemeeter faders, moved together by `VolumeGroup.cs`) and jumps through the track.
  - `Sensors/Kinect1.cs` - the Kinect v1, through the SDK 1.8 loaded at run time, converted to the same
    25-joint layout as the Kinect v2.
  - `Simulation/` - a synthetic skeleton used by the tests and demo mode.
- `src/KinectController` - the WPF app: Kinect v2 input, the screens, tray icon, sounds, the on-screen level,
  and Windows' media controls (`Services/WindowsMediaPlayer.cs`).
- `tests/KinectController.Tests` - `dotnet test` drives the whole engine with synthetic people and audio.

Your gestures, targets and rules are saved in `%AppData%\KinectController`.

`KinectController.exe --demo --screenshots <folder>` renders every screen, overlay and dialog to PNG files,
which is a quick way to check the layout after changing the UI.

## Good to know

- The Kinect's emitters stay on while the app runs. Closing the window keeps it running near the clock;
  use the tray icon to pause or exit.
- Targets are positions relative to the Kinect. If you move the sensor, redo the pointing samples.
- Only one person is followed at a time: whoever was in view first, otherwise the closest.

## With a Kinect v1

- It cannot tell an open hand from a closed one. Gestures are matched on movement alone (ones recorded with
  a Kinect v2 are re-learnt that way automatically), and "point and grip" rules do not work: use a snap or
  "keep pointing" instead.
- If you sit at a desk, tick "Kinect v1: follow only my upper body" in Settings. It switches on the sensor's
  seated mode, which keeps track of your head, shoulders and arms when the desk hides the rest of you.
- Its tracking is coarser and jitterier than the v2's, so expect gestures to need more distinct movements and
  targets to be further apart.
- The Kinect v1 support is tested against a stand-in for its SDK (built from the real SDK 1.8's API), not yet
  with a real sensor.

## License

MIT – see [LICENSE](LICENSE). The Kinect SDKs, Voicemeeter and the Philips Hue API are not part of this
project and come under their own terms.
