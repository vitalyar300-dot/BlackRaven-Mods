# Black Raven Mod Repository

This repository is the public HTTPS source for the BLACK RAVEN SCUM Mod Launcher.

## Add a mod

Create one folder per mod inside `files/`, containing `mod.json` and its `.pak` file (plus `.sig` when supplied):

```text
files/
  my-first-mod/
    mod.json
    MyMod_P.pak
    MyMod_P.sig
manifest.json
Build-Manifest.ps1
```

`mod.json` example:

```json
{
  "id": "my-first-mod",
  "name": "My first mod",
  "description": "Description shown in the launcher",
  "category": "COMMUNITY",
  "version": "1.0.0",
  "accent": "#713FC1"
}
```

## Generate the launcher manifest

Run in PowerShell from this folder:

```powershell
.\Build-Manifest.ps1 -BaseUrl "https://raw.githubusercontent.com/vitalyar300-dot/BlackRaven-Mods/main/files"
```

Commit and push `manifest.json` and the `files/` directory. Set the launcher's catalog URL to:

`https://raw.githubusercontent.com/vitalyar300-dot/BlackRaven-Mods/main/manifest.json`

The launcher downloads every listed mod and validates each file's SHA-256 hash.

## Large files

GitHub blocks regular Git files larger than 100 MiB. Use Git LFS for larger PAK files. Browser uploads are limited to 25 MiB per file.

Only publish mods you are authorized to redistribute. Never commit signing private keys, credentials, or secrets.
