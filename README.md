# EbiFetch

EbiFetch is a lightweight, deterministic mod sync suite for SPT and Fika.

**Author:** PFAFFO  
**Version:** 0.0.1  
**SPT Version:** 4.1.6  
**License:** MIT

This mod has a server component (`readJsonConfig`) and a client component (`bepinexConfig`).

## Build

Open `EbiFetch.sln` or run:

```sh
dotnet build EbiFetch.sln -c Release
```

The server project builds the client project first and creates `EbiFetch.zip` in this folder. The archive contains both DLLs and, if the server template needs it, `config.json`.

## Install

Extract `EbiFetch.zip` into the SPT game folder. The archive places the server DLL under `SPT_Runtime/user/mods/EbiFetch/` and the client DLL under `BepInEx/plugins/`.

The client project's build target also copies its DLL to the SPT installation selected in the wizard.

## Projects

- `Server/EbiFetch.csproj`: .NET 10 server mod
- `Client/EbiFetch.csproj`: BepInEx client plugin

Edit `Server/` and `Client/` independently. They share the mod name and version, but each has its own entry point.
