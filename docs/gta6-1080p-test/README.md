# GTA VI 1080p test (PPSA38500 v01.002.001)

1. Copy `GTA6-1080p-render-size.xml` and `PPSA38500.json` into the emulator user folder's `patches` directory
   (on Windows: `C:\sharpemu-user\user\patches`). Keep the file name: the patch id in `PPSA38500.json` includes it.
2. Run with `SHARPEMU_VIDEOOUT_DISPLAY=hd` so the game sees an HD display.

Without the patch, GTA VI's base-PS5 preset sets a 3840x2160 render config before the HD display result is applied, so
the render config and the six phase viewports stay at 4K and the 2D UI lands in the top-left quarter. The patch replaces
the two size getter calls in the render-config fill with 1920 and 1080.
