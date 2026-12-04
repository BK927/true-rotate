# Releasing to the Microsoft Store

1. Bump `Version` in `Package.appxmanifest` (`Identity/@Version`). It is the only version
   source; the exe and diagnostics read it from there.
2. Build the upload package and run the static checks:

   ```powershell
   .\scripts\Build-StorePackage.ps1
   ```

   Produces `AppPackages\TrueRotate_<version>_x64.msixupload` and fails if, among other
   things, the .NET runtime or Windows App SDK is missing from the package.
3. Launch-test it on a clean Windows (needs Windows Sandbox):

   ```powershell
   .\scripts\Test-InSandbox.ps1
   .\scripts\Test-InSandbox.ps1 -Language zh-Hans-CN
   ```

   A sandbox window opens, the package is installed and started, Settings is opened
   from the tray icon and "Copy diagnostics" pressed, and the script reports
   PASSED/FAILED with screenshots. Mouse input stays inside the sandbox, so the PC can
   be used meanwhile. Add `-KeepOpen` to leave the sandbox running for manual checks.
4. Upload the `.msixupload` in Partner Center. For updates, consider a gradual package
   rollout and check **Health** and **Reviews** about a week after release.

Why: this machine has the .NET SDK and runtimes installed, so a package that silently
depends on them still works here. Store builds 1.0.0-1.0.2 were framework-dependent on
.NET 10 and failed to launch on PCs without it; both checks above catch that.
