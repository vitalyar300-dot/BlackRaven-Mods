# Isolated installer smoke tests

Run on Windows from the isolated repository root:

```powershell
dotnet run --project launcher/InstallerTests/InstallerTests.csproj
```

This console project compiles the production installer source directly, without WPF or test-framework packages. A test-only message handler serves fixed bytes in memory. All installed files are scratch fixtures in a uniquely named OS temporary directory; the game executable marker is text and is never executed. No request goes to the internet, and no real game library, settings, process or vendor signature is touched.

The fixture with a matching `.sig` filename confirms package-pairing enforcement and unchanged byte placement. The sidecar is inert text, not a valid signature; these tests do not attest cryptographic validity or that SCUM would load the fixture. Two failed-update tests cover a same-length integrity mismatch in staging and an injected exception after the old managed directory moves to backup. Neither simulates a power loss or process kill.