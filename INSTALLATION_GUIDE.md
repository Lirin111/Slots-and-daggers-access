# Slots And Daggers - Accessibility Mod - Installation Guide

## Important: Manual Setup Required

Due to the game folder location restrictions, you'll need to complete the setup manually. Follow these steps carefully:

## Step 1: Install MelonLoader

1. Download MelonLoader from: https://github.com/LavaGang/MelonLoader/releases
   - Download the latest version (v0.6.x or newer)
2. Run the MelonLoader installer
3. Point it to your Slots and Daggers game executable: `E:\Games\Slots.and.Daggers.v1.0.19\Slots and Daggers.exe`
4. Let it install - this will create a `MelonLoader` folder and `Mods` folder in your game directory

## Step 2: Locate Required DLL References

After MelonLoader is installed, you need to find these DLL files for the build process:

**In the game folder `E:\Games\Slots.and.Daggers.v1.0.19\MelonLoader\`:**
- `MelonLoader.dll`
- `0Harmony.dll`

**In `E:\Games\Slots.and.Daggers.v1.0.19\MelonLoader\Managed\`:**
- `Assembly-CSharp.dll` (the game's main code)
- `UnityEngine.dll`
- `UnityEngine.CoreModule.dll`
- `UnityEngine.UI.dll`
- `Unity.TextMeshPro.dll`
- `UnityEngine.UIModule.dll`
- `UnityEngine.IMGUIModule.dll`

## Step 3: Update Project References

Edit the file: `E:\Game codes\Slots And Daggers\AccessibilityMod\SlotsAndDaggersAccessibilityMod.csproj`

Make sure all the `<Reference>` paths point to the correct locations where you found the DLLs in Step 2.

For example, if your game is at `E:\Games\Slots.and.Daggers.v1.0.19\`, the paths should be:
```xml
<Reference Include="MelonLoader">
  <HintPath>E:\Games\Slots.and.Daggers.v1.0.19\MelonLoader\MelonLoader.dll</HintPath>
  <Private>False</Private>
</Reference>
```

## Step 4: Build the Mod

Open PowerShell and run:

```powershell
cd "E:\Game codes\Slots And Daggers\AccessibilityMod"
dotnet build SlotsAndDaggersAccessibilityMod.csproj -c Release
```

The compiled DLL will be at:
```
E:\Game codes\Slots And Daggers\AccessibilityMod\bin\Release\net6.0\SlotsAndDaggersAccessibilityMod.dll
```

## Step 5: Install the Mod

1. Copy `SlotsAndDaggersAccessibilityMod.dll` to:
   ```
   E:\Games\Slots.and.Daggers.v1.0.19\Mods\
   ```

2. Copy TOLK dependencies from `E:\Game codes\Slots And Daggers\` to `E:\Games\Slots.and.Daggers.v1.0.19\`:
   - `Tolk.dll`
   - `nvdaControllerClient32.dll`
   - `nvdaControllerClient64.dll`

## Step 6: Install a Screen Reader

If you don't have one already, install NVDA (recommended, free):
- Download from: https://www.nvaccess.org/download/
- Install and configure it
- Make sure it's running before you start the game

## Step 7: Test the Mod

1. Start your screen reader (e.g., NVDA)
2. Launch Slots and Daggers
3. Wait for the game to load
4. You should hear: "Slots And Daggers Accessibility Mod loaded successfully"
5. Navigate the menu with Tab or Arrow keys - buttons should be announced

## Troubleshooting

### Build Errors

If you get compilation errors about missing references:
- Double-check all DLL paths in the `.csproj` file
- Make sure MelonLoader is properly installed
- Verify the game version matches (v1.0.19)

### Mod Doesn't Load

1. Check `E:\Games\Slots.and.Daggers.v1.0.19\MelonLoader\Latest.log` for errors
2. Verify the mod DLL is in the `Mods` folder
3. Make sure MelonLoader shows up when the game starts (you'll see a console window briefly)

### No Speech

1. Verify your screen reader is running BEFORE starting the game
2. Check that Tolk.dll and NVDA DLLs are in the game root folder (not in Mods folder)
3. Try with NVDA specifically as it's the most compatible
4. Check Windows sound settings - make sure the screen reader has audio output

### Game Won't Start

- If the game crashes on startup, check the MelonLoader log
- Try removing the mod temporarily to see if it's causing the issue
- Make sure you're using a compatible MelonLoader version

## Quick Checklist

- [ ] MelonLoader installed in game directory
- [ ] Mods folder exists at `E:\Games\Slots.and.Daggers.v1.0.19\Mods\`
- [ ] Project references updated with correct DLL paths
- [ ] Mod compiled successfully
- [ ] `SlotsAndDaggersAccessibilityMod.dll` copied to Mods folder
- [ ] `Tolk.dll` copied to game root folder
- [ ] NVDA DLL files copied to game root folder
- [ ] Screen reader (NVDA/JAWS) installed and running
- [ ] Game launches and mod announces itself

## What the Mod Provides

### Menu Navigation
- All menu buttons announce their names when focused
- Main menu, pause menu, settings, etc.

### Game State Announcements
- "Your turn. Spin the slots"
- "Enemy attack phase"
- "Level Selection"
- "Equipment Selection"
- etc.

### Combat Information
- Attack damage amounts (physical/magical)
- Health changes
- Shield status
- Coin gains
- Critical hits and mega criticals

### Enemy Information
- Enemy names
- Enemy health
- "Enemy defeated!" announcements

### Status Updates
- Current health and max health
- Shield values
- Total coins

## Support

If you need help:
1. Check the MelonLoader log file for specific errors
2. Verify all files are in the correct locations
3. Make sure screen reader is running first
4. Try with NVDA if using a different screen reader

Good luck, and enjoy accessible gaming!
