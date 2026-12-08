# FAQ

**Q:** What is Lilypad Mod Manager?

**A:** A community fork of the open-source Lilypad, which Nexus Mods discontinued in January 2026. It
stays a general mod manager for the games upstream supported, with extra work aimed at running large Cyberpunk
2077 modpacks on many Windows and Linux machines: a one-file setup export (`.lpd`), a same-setup check across
machines, and game file checks through Steam and GOG sign-in.

**Q:** Is it made by Nexus Mods?

**A:** No. It is an independent project and is not made, endorsed or supported by Nexus Mods. It still uses the
Nexus Mods website and API for downloads and collections.

**Q:** Which platforms are supported?

**A:** Windows and Linux (including games run through Proton or Wine). macOS is not a target.

**Q:** Why is part of it written in Rust?

**A:** The owner prefers new logic in Rust. The database, the setup file format, game folder scans, Steam
library detection, the mod file store and the sync decisions already run in the native library in `native/`;
the UI, the Nexus Mods API client and game support stay C#. See `docs/agents/rust-migration.md`.

**Q:** Does it send telemetry?

**A:** No. Upstream's telemetry code was removed.
