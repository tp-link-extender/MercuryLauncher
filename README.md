# Mercury Launcher

Launcher for [Mercury Core](https://github.com/tp-link-extender/MercuryCore)-based game creation platforms

## Build

Comes with approximate sizes

### Windows

`dotnet publish --nologo -o ./out -r win-x64`  
20.55MB trimmed + no symbols

### Linux

`dotnet publish --nologo -o ./out -r linux-x64`  
20.78MB trimmed + no symbols

On NixOS, use `./publish-linux.sh` instead, which needs Podman. NixOS's own .NET SDK makes a launcher that only runs on NixOS.
