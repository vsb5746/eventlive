# Installer (M3)

`EventStudio.iss` (Inno Setup) is built in milestone M3 (§14): installs to `Program Files\EventStudio`,
creates `%ProgramData%\EventStudio`, adds firewall rules for TCP 80/443 (+ UDP SRT port for Home Base),
shortcuts, optional start-with-Windows, and an uninstaller that keeps data unless asked.
