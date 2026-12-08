# Releasing to the Microsoft Store

1. Bump `Version` in `Package.appxmanifest` (`Identity/@Version`). It is the only version
   source; the exe and diagnostics read it from there.
2. Build the upload package and run the static checks:

   ```powershell
   .\scripts\Build-StorePackage.ps1
   ```

   Produces `AppPackages\TrueRotate_<version>_x64.msixupload` and fails if, among other
   things, the .NET runtime or Windows App SDK is missing from the package, or if the
   packaged `resources.pri` is stale (the script clears the upload layout first, because
   MSBuild reused an old one and shipped old XAML with new code).
3. Launch-test it on a clean Windows (needs Windows Sandbox):

   ```powershell
   .\scripts\Test-InSandbox.ps1
   .\scripts\Test-InSandbox.ps1 -Language zh-Hans-CN
   ```

   A sandbox window opens, the package is installed and started, Settings is opened
   from the tray icon, the "Report by email" button is checked for, "Copy diagnostics"
   is pressed (the report must show the user folder as `%USERPROFILE%`), and the script reports
   PASSED/FAILED with screenshots. Mouse input stays inside the sandbox, so the PC can
   be used meanwhile. Add `-KeepOpen` to leave the sandbox running for manual checks.
4. Upload the `.msixupload` in Partner Center. For updates, consider a gradual package
   rollout and check **Health** and **Reviews** about a week after release.
   The Store listing's support contact must match the address in the app
   (`SupportEmail` in `SettingsWindow.xaml.cs`) and in `PRIVACY.md`.

Why: this machine has the .NET SDK and runtimes installed, so a package that silently
depends on them still works here. Store builds 1.0.0-1.0.2 were framework-dependent on
.NET 10 and failed to launch on PCs without it; both checks above catch that.
