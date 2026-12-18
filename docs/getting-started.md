# Getting started

Sextant does not ship its own Git. Clone, commit, push, hooks, and Git LFS all go through the `git` on your machine. Install Git before you open a repository. Install Git LFS as well when a repository stores large files that way.

Published builds are on the [releases page](https://github.com/SneWs/Sextant/releases). Each tagged release has seven downloads:

| Platform | File | What you run |
| --- | --- | --- |
| macOS Apple silicon | `Sextant-osx-arm64.tar` | `Sextant.app` |
| Windows x64 | `Sextant-win-x64.zip` | `Sextant.exe` |
| Windows arm64 | `Sextant-win-arm64.zip` | `Sextant.exe` |
| Ubuntu/Debian x64 | `Sextant-linux-x64.deb` | `Sextant` on `PATH` |
| Ubuntu/Debian arm64 | `Sextant-linux-arm64.deb` | `Sextant` on `PATH` |
| Fedora x64 | `Sextant-linux-x64.rpm` | `Sextant` on `PATH` |
| Fedora aarch64 | `Sextant-linux-arm64.rpm` | `Sextant` on `PATH` |

There is no Intel macOS build. You can also build Linux from source, described at the end of this page.

Installing a release from that page is free, and so is a build you make from source. The terms are in the [license](../LICENSE).

Check for update asks GitHub which release is current. On macOS the item is in the Sextant menu. On Windows and Linux it is under Help. A check also runs when Sextant starts, and a newer release is offered each time until you choose Do not prompt me for new updates again. That choice is saved, and the startup check stays quiet while it is set. Check for update still looks. Download is the file for this computer. Quit Sextant and install that file. Settings and open tabs stay on disk. The Microsoft Store copy does not show Check for update and does not contact GitHub. The Store delivers that copy's updates.

## macOS

Install Git and Git LFS with Homebrew:

```bash
brew install git git-lfs
git lfs install
```

`git lfs install` writes the filters into your Git config once per user. A repository that already uses LFS still needs `git-lfs` on `PATH`, because checkout and the LFS commands call it.

Download `Sextant-osx-arm64.tar` from the latest release, then extract and move the app:

```bash
tar -xf Sextant-osx-arm64.tar
mv Sextant.app /Applications/
open /Applications/Sextant.app
```

A notarized build opens under Gatekeeper. If macOS reports the app as damaged, the download still has the quarantine flag and the ticket was not stapled. After you trust the file, clear that flag and open it again:

```bash
xattr -dr com.apple.quarantine /Applications/Sextant.app
open /Applications/Sextant.app
```

To update, choose Check for update in the Sextant menu, or quit Sextant, download the new tar, extract it, and replace `/Applications/Sextant.app`. Settings stay in `~/Library/Application Support/Sextant`.

## Windows

Install [Git for Windows](https://git-scm.com/download/win). In the installer, include Git LFS. When the install finishes, open a new terminal and check both tools:

```bat
git --version
git lfs version
```

If `git lfs` is not a command, install [Git LFS](https://git-lfs.com/) and run `git lfs install`.

Download `Sextant-win-x64.zip` on 64-bit Windows, or `Sextant-win-arm64.zip` on Windows on Arm. Extract the whole zip and run `Sextant.exe`. Keep the extracted files together. The executable expects the libraries that sit beside it.

To update a zip install, choose Check for update under Help, or quit Sextant, download the new zip, and replace that folder. A copy from the Microsoft Store updates through the Store and has no Check for update item. Settings stay in `%APPDATA%\Sextant`, which is `C:\Users\<you>\AppData\Roaming\Sextant`.

A WSL or Windows git command can ask for the SSH key passphrase in a window. A checkbox on that window keeps it for later prompts in that repository, including Git LFS, until Sextant closes. It is not written to disk.

## WSL (Windows only)

On Windows 11, Sextant also looks for WSL2. When a distribution is installed, File → Open from WSL, and the empty window, offer that distribution. The folder comes from the distribution. That tab runs the distribution's `git`, so it uses that install's config, hooks, and credential helpers. A folder opened from `\\wsl.localhost\` or `\\wsl$\` is treated the same way. Windows Git is still used for repositories that live on Windows.

## Linux

Install `git` and `git-lfs` from your distribution, then run `git lfs install` once.

Download the package for your distribution from the releases page and install it. The package puts the app in `/opt/Sextant`, links `Sextant` onto `PATH`, and installs the desktop entry and icon for the application menus.
The Linux builds require glibc 2.38 or newer. Package installation and runtime dependency loading were checked on Ubuntu 24.04 and 26.04, Debian 13, and Fedora 43. Ubuntu 22.04 and Debian 12 have an older glibc.

Ubuntu and Debian:

```bash
sudo apt install ./Sextant-linux-x64.deb
```

On arm64 Ubuntu/Debian, use `Sextant-linux-arm64.deb` instead. Fedora:

```bash
sudo dnf install ./Sextant-linux-x64.rpm
```

On aarch64 Fedora, use `Sextant-linux-arm64.rpm` instead.

To update, choose Check for update under Help, or install the new package the same way. Settings stay in `$XDG_CONFIG_HOME/sextant`, or `~/.config/sextant` when `XDG_CONFIG_HOME` is unset.

You can also build from source. From a clone of this repository, with the [.NET 10 SDK](https://dotnet.microsoft.com/download) installed:

```bash
dotnet publish src/Sextant.csproj -c Release
```

The publish output includes `sextant.desktop` and the Sextant icon next to the executable. The first launch copies that desktop file into `~/.local/share/applications`, or `$XDG_DATA_HOME/applications` when that variable is set, if a copy is not already there. The copied entry points at the executable you launched.

To update a build you published yourself, quit Sextant and replace that folder.

### Hyprland

Sextant runs natively on Wayland under Hyprland. Without window rules, two things can misbehave:

- Resizing a window can leave it mostly transparent if Hyprland composites the surface's alpha channel (`force_rgbx` keeps titled windows opaque).
- Dragging a dock pane opens untitled helper windows for the drag preview and dock targets. If Hyprland tiles, resizes, or focuses those windows, the drag loses pointer capture and the dock targets disappear immediately.

#### Omarchy (`~/.config/hypr/hyprland.lua`)

Add these rules at the bottom of `~/.config/hypr/hyprland.lua` (after `require("default.hypr.toggles")`), then run `hyprctl reload`:

```lua
-- Exclude Sextant from Omarchy's floating-workspace resize/center open rule
-- and skip hyprbars on client-side decorated or borderless windows.
o.window("^Sextant$", {
  float = true,
  ["hyprbars:no_bar"] = "csd",
})

-- Keep titled windows (main window, dialogs, floating dock hosts) opaque on resize.
hl.window_rule({
  match = { class = "^Sextant$", title = "^.+$" },
  force_rgbx = true,
  opacity = "1.0 override 1.0 override",
})

-- Keep untitled dock overlay/preview windows floating, frameless, and non-focusing.
hl.window_rule({
  match = { class = "^Sextant$", title = "^$" },
  float = true,
  no_focus = true,
  no_initial_focus = true,
  no_follow_mouse = true,
  no_anim = true,
  no_shadow = true,
  no_blur = true,
  border_size = 0,
  decorate = false,
  ["hyprbars:no_bar"] = true,
})
```

On vanilla Hyprland with Lua config, use the two `hl.window_rule` blocks above without the `o.window` call or `hyprbars:no_bar` fields.

#### Standard Hyprland (`~/.config/hypr/hyprland.conf`, Hyprland 0.53+)

```ini
windowrule {
  name = sextant-opaque
  match:class = ^Sextant$
  match:title = ^.+$
  force_rgbx = true
  opacity = 1.0 override 1.0 override
}

windowrule {
  name = sextant-dock-helpers
  match:class = ^Sextant$
  match:title = ^$
  float = true
  no_focus = true
  no_initial_focus = true
  no_follow_mouse = true
  no_anim = true
  no_shadow = true
  no_blur = true
  border_size = 0
  decorate = false
}
```

## First launch

The empty window offers Open, Clone, and Init. On Windows 11, with a WSL2 distribution installed, it also offers Open from WSL; see [WSL (Windows only)](#wsl-windows-only).

- **Open** chooses a folder that is already a Git repository.
- **Clone** copies a remote repository into a new folder and opens it. The remote URL and credentials are handled by your Git credential helper, the same way `git clone` works in a terminal.
- **Init** creates a new repository in a folder you choose.

If Sextant cannot find `git`, a banner offers **Locate git**. You can also set the executable under Settings, Git. An empty path means the `git` on `PATH`.

File, Open repository is Ctrl+O on Windows and Linux, and Command+O on macOS.

## Build from source

You need the .NET 10 SDK and `git` on `PATH`.

```bash
dotnet run --project src/Sextant.csproj
```

```bash
dotnet test Sextant.slnx
```

The test command builds the shared tests and the tests for the operating system you are on. On macOS, `dotnet build` and `dotnet run` produce `src/bin/Debug/Sextant.app`.
