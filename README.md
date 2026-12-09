# Dynamic Hotbar

Switch between your number key items with the mouse wheel. A clean hotbar fades in at the bottom of the screen while you switch, then gets out of the way.

![The hotbar while switching](screenshots/1-hotbar.png)

Single player and multiplayer. Only the players who want it need the mod. Requires [RedLoader](https://github.com/ToniMacaroni/RedLoader) 0.8.6.

## How it works

- **Mouse wheel down / up** takes out the next / previous item from your number keys, in the same order as the keys (1 to 9, then 0).
- The hotbar shows the items you put on your number keys, each with its key and, for stacks like spears or sticks, how many you carry. The item you are switching to is highlighted and named above the bar.
- It appears only while you switch, by wheel or by number key, and fades out a moment later. During normal play the screen stays clear.
- Scrolling quickly only moves the highlight; the item comes out once the wheel rests, so you can flick past several items without playing every animation. Smooth-scrolling mice and touchpads move one item per full notch.
- You can scroll in the middle of a swing, a bow draw or while a torch is being lit: the highlight moves at once and the item comes out as soon as your hands are free.
- **Quick hands:** putting an item away and drawing the next plays at double speed, for wheel switches and number keys alike. Switching from the shovel to the axe takes about half a second instead of almost one.

![Close up](screenshots/2-close-up.png)

Items go on the number keys the usual way: in the inventory, hover an item and press a number. The wheel skips empty keys, items you no longer carry (shown faded), food and drinks (so the wheel never eats anything), and keys that only hold a left hand item, like the flashlight.

## When the wheel is left alone

The wheel only switches items in plain first person play. It does nothing while:

- the inventory, a menu, the book, the chat, the console or any screen with a cursor is open;
- you are placing a blueprint, building, gliding, in the golf cart or another vehicle;
- you are swimming, under water, on a rope or climbing;
- the game itself has switched the number keys off, for example in a cutscene;
- you hold something that uses the wheel itself: the GPS locator and tracker, binoculars, the action camera, the radio, the walkie-talkie, the books and the bunker map;
- you fly a drone with the [Drones](https://sotf-mods.com/) mod, fly with the [Wingsuit](https://sotf-mods.com/) mod or sit in a seat with the [Joyride](https://sotf-mods.com/) mod.

## Multiplayer

Everything happens on your own computer and goes through the game's own number key switching, so other players see you change items exactly as if you had pressed the key. Players without the mod are not affected.

## Install

Copy the contents of the zip into the game folder, so that `Mods/DynamicHotbar.dll` and `Mods/DynamicHotbar/manifest.json` end up in the game's `Mods` folder.

## Building

`dotnet build -c Release`. The project expects the game in the default Steam folder; pass `-p:GameDir=...` if yours is elsewhere. The release zip is written to `ReleaseBuild/`.

## License

MIT
