# UIAccess in Packaged (MSIX) WinUI 3 / Desktop Apps

A concise reference of what Windows actually requires for `uiAccess="true"` in a sideloaded MSIX package, why it commonly fails, and how to wire it cleanly into a `.NET` / Windows App SDK `.csproj`.

---

## 1. The "True Requirements"

To get a running packaged process with `TokenUIAccess = 1` (bypassing UIPI so it can receive Raw Input / interact above elevated windows without running as Administrator):

1. **Declare UIAccess in *both* manifests**
   - **`Package.appxmanifest`** — add the restricted capability alongside `runFullTrust`:
     ```xml
     <!-- Ensure xmlns:rescap="http://schemas.microsoft.com/appx/manifest/foundation/windows10/restrictedcapabilities" is on <Package> -->
     <Capabilities>
       <rescap:Capability Name="runFullTrust" />
       <rescap:Capability Name="uiAccess" />
     </Capabilities>
     ```
   - **Win32 `app.manifest`** (embedded in the `.exe`) — add `<trustInfo>`:
     ```xml
     <trustInfo xmlns="urn:schemas-microsoft-com:asm.v3">
       <security>
         <requestedPrivileges>
           <requestedExecutionLevel level="asInvoker" uiAccess="true" />
         </requestedPrivileges>
       </security>
     </trustInfo>
     ```

2. **Sign *BOTH* the inner `.exe` (before `MakeAppx` packs it) *AND* the outer `.msix`** *(the #1 trap!)*
   - Signing only the `.msix` is **not enough** for sideloaded third-party packages.
   - Internally, `daxexec.dll` (`VerifyFileIsTrustedAndInPackage`) checks for a Microsoft-only PPL trust label (`S-1-19-512-4096`). Third-party sideloaded packages don't have it, so `appinfo.dll` falls back to `consent.exe` (`CuiGetBinarySignature`), which checks the **inner `.exe`'s** Authenticode signature directly. If the inner `.exe` is unsigned, launch fails with `0x8007202B`.
   - The certificate must chain to a trusted root (e.g., Azure Trusted Signing, a public code-signing cert, or a locally trusted cert in `LocalMachine\Root` / `TrustedPeople`).

3. **One-time Administrator approval at install time (not at runtime)**
   - All MSIX apps are staged into `C:\Program Files\WindowsApps\` by `AppXSvc` — that is *not* why Admin is required.
   - Instead, `AppXDeploymentExtensions.onecore.dll` (`UIAccessCapabilityHandler::EvaluateRequest`) enforces an explicit install-time gate: non-admin users cannot install a package declaring `<rescap:Capability Name="uiAccess" />` (`0x80070005` `E_ACCESSDENIED`) unless it carries a Microsoft-signed `.sccd` custom capability (`Microsoft.uiAccessStandardUserInstall_8wekyb3d8bbwe`), which isn't issued for sideloaded third-party apps.
   - Once installed, launching the app shows **no UAC prompt**. Windows automatically grants `UIAccess=1` (at High integrity `0x3000` for split-token admin accounts, or Medium-Plus `0x2010` for standard users).

4. **Disable UIAccess for Debug (F5) builds**
   - Visual Studio's loose-file Debug deployment is unsigned, so keeping `uiAccess` active in `Debug` will block F5 launches. Strip it in `Debug` builds.

### Other limitations

- **Microsoft Store distribution requires Microsoft's approval.** `uiAccess` is a restricted capability. Sideloaded packages can declare it without approval, but a Store submission that declares it must explain how the app uses it in Partner Center (on the submission's *Submission options* page), and the submission is reviewed against Store policy before it can be published. Approval is not guaranteed. See: (See: https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/app-capability-declarations#restricted-capability-list)
- **Administrator Protection may prevent UIAccess from working (unconfirmed).** This was found by decompiling Windows components, and Microsoft does not appear to document it. Administrator Protection replaces the split-token admin model that point 3 assumes, so the integrity levels listed there may not apply. If a user reports that UIAccess isn't working, check whether they have Administrator Protection enabled.

---

## 2. Common Errors & What They Actually Mean

| Error / Event | Where | Actual Cause |
|---|---|---|
| **`0x8007202B`** (`ERROR_DS_REFERRAL`), Event ID **205** | `Microsoft-Windows-AppModel-Runtime/Admin` | **Inner `.exe` inside the `.msix` is unsigned.** (The Event 205 text is misleading; `consent.exe` rejected the unsigned binary.) |
| **`0x80070032`** (`ERROR_NOT_SUPPORTED`) | Launch / Event Viewer | `uiAccess="true"` is in `app.manifest`, but `<rescap:Capability Name="uiAccess" />` is missing from `Package.appxmanifest`. |
| **`0x80070005`** (`E_ACCESSDENIED`) | App Installer / `Add-AppxPackage` | Attempting to install a `uiAccess` `.msix` as a non-admin user. |
| **`0x800702E4`** (`ERROR_ELEVATION_REQUIRED`), Event ID **207** | `Microsoft-Windows-AppModel-Runtime/Admin` | Normal initial launch failure before Windows retries via the `appinfo` UIAccess launch path. Harmless if the app launches and has `UIAccess=1`. |

---

## 3. `.csproj` Setup (Debug F5 + Optional User-Only Build + Automated Signing)

### A. Manifest files
- Keep `Package.appxmanifest` as a **single file** containing `<rescap:Capability Name="uiAccess" />` (so Visual Studio's Manifest Designer continues to work).
- Keep `app.manifest` with `uiAccess="true"`.
- Add `app.nouiaccess.manifest` (copy of `app.manifest` with `uiAccess="false"`, Build Action = `None`).

### B. Conditional `EnableUIAccess` and automatic manifest stripping

In `.csproj` (replace `<ApplicationManifest>app.manifest</ApplicationManifest>`):

```xml
<EnableUIAccess Condition="'$(EnableUIAccess)' == '' and '$(Configuration)' == 'Release'">true</EnableUIAccess>
<EnableUIAccess Condition="'$(EnableUIAccess)' == ''">false</EnableUIAccess>
<ApplicationManifest Condition="'$(EnableUIAccess)' == 'true'">app.manifest</ApplicationManifest>
<ApplicationManifest Condition="'$(EnableUIAccess)' != 'true'">app.nouiaccess.manifest</ApplicationManifest>
```

Keep packages at the project root (already ignored by Visual Studio's default `.gitignore` `AppPackages/` rule) so long configuration names don't push the `.msix` path past `MAX_PATH` (260 chars), which causes `signtool.exe` to fail:

```xml
<AppxPackageDir>$(MSBuildProjectDirectory)\AppPackages\</AppxPackageDir>
```

Add the inline task to strip `<rescap:Capability Name="uiAccess" />` from the generated `AppxManifest.xml` whenever `EnableUIAccess != true`:

```xml
<!-- Strip <rescap:Capability Name="uiAccess" /> from generated AppxManifest.xml when EnableUIAccess != true -->
<UsingTask TaskName="StripUIAccessCapability"
           TaskFactory="RoslynCodeTaskFactory"
           AssemblyFile="$(MSBuildToolsPath)\Microsoft.Build.Tasks.Core.dll">
  <ParameterGroup>
    <ManifestPath ParameterType="System.String" Required="true" />
  </ParameterGroup>
  <Task>
    <Using Namespace="System.Xml" />
    <Code Type="Fragment" Language="cs">
      <![CDATA[
        var doc = new XmlDocument();
        doc.PreserveWhitespace = true;
        doc.Load(ManifestPath);

        const string rescapNs = "http://schemas.microsoft.com/appx/manifest/foundation/windows10/restrictedcapabilities";
        var nodes = doc.GetElementsByTagName("Capability", rescapNs);
        bool modified = false;

        for (int i = nodes.Count - 1; i >= 0; i--)
        {
            var el = nodes[i] as XmlElement;
            if (el != null && el.ParentNode != null &&
                string.Equals(el.GetAttribute("Name"), "uiAccess", System.StringComparison.OrdinalIgnoreCase))
            {
                el.ParentNode.RemoveChild(el);
                modified = true;
            }
        }

        if (modified)
            doc.Save(ManifestPath);
      ]]>
    </Code>
  </Task>
</UsingTask>

<!-- Forces manifest regeneration if EnableUIAccess changes across incremental builds -->
<Target Name="_TrackEnableUIAccessChange"
        AfterTargets="_CalculateInputsForGenerateCurrentProjectAppxManifest"
        BeforeTargets="_GenerateCurrentProjectAppxManifest">
  <WriteLinesToFile File="$(IntermediateOutputPath)EnableUIAccess.flag"
                    Lines="$(EnableUIAccess)"
                    Overwrite="true"
                    WriteOnlyWhenDifferent="true" />
  <ItemGroup>
    <_GenerateCurrentProjectAppxManifestInput Include="$(IntermediateOutputPath)EnableUIAccess.flag" />
  </ItemGroup>
</Target>

<Target Name="StripUIAccessFromAppxManifest"
        AfterTargets="AfterGenerateAppxManifest"
        Condition="'$(EnableUIAccess)' != 'true' and Exists('$(FinalAppxManifestName)')">
  <StripUIAccessCapability ManifestPath="$(FinalAppxManifestName)" />
</Target>
```

### C. Automated Inner `.exe` + Outer `.msix` Signing (Git-safe & AppLocker-safe)

These targets are written for Azure Trusted Signing. For a certificate in the Windows certificate store or a `.pfx` file, keep the same two targets (sign the `.exe` before `_GenerateAppxPackageFile`, sign the `.msix` after it) and change the `signtool sign` arguments in the task, replacing `/dlib` and `/dmdf` with `/sha1 <thumbprint>` or `/f <file.pfx> /p <password>`. Also change the targets' `Condition` attributes, which currently skip signing unless the Azure dlib and metadata files exist. In every case, the certificate's subject must exactly match the `Publisher` attribute of `<Identity>` in `Package.appxmanifest`, or the `.msix` signing step fails.

Keep private signing paths in a local **`Signing.props.user`** next to `.csproj` (automatically ignored by `.gitignore`'s `*.user` rule and never overwritten by Visual Studio):

```xml
<Project>
  <PropertyGroup>
    <AzureSigningDlibPath>C:\Path\To\AzureTrustedSigningClientDlib-x64\Azure.CodeSigning.Dlib.dll</AzureSigningDlibPath>
    <AzureSigningMetadataPath>C:\Path\To\AzureCodeSigning.json</AzureSigningMetadataPath>
    <AzureSigningTimestampUrl>http://timestamp.acs.microsoft.com</AzureSigningTimestampUrl>
    <!-- Optional: pin a specific signtool.exe (avoid naming this SignToolPath — MSBuild reserves that name!) -->
    <!-- <AzureSignToolExe>C:\Program Files (x86)\Windows Kits\10\bin\10.0.26100.0\x64\signtool.exe</AzureSignToolExe> -->
  </PropertyGroup>
</Project>
```

Then add these targets to `.csproj` (safe to commit — skips cleanly for contributors who don't have `Signing.props.user`):

```xml
<Import Project="Signing.props.user" Condition="Exists('Signing.props.user')" />

<PropertyGroup>
  <AzureSigningTimestampUrl Condition="'$(AzureSigningTimestampUrl)' == ''">http://timestamp.acs.microsoft.com</AzureSigningTimestampUrl>
</PropertyGroup>

<!-- Launches signtool.exe directly via Process.Start (avoids MSBuild <Exec> temp .cmd scripts blocked by AppLocker) -->
<UsingTask TaskName="RunAzureSignTool"
           TaskFactory="RoslynCodeTaskFactory"
           AssemblyFile="$(MSBuildToolsPath)\Microsoft.Build.Tasks.Core.dll">
  <ParameterGroup>
    <SignToolExe ParameterType="System.String" Required="true" />
    <DlibPath ParameterType="System.String" Required="true" />
    <MetadataPath ParameterType="System.String" Required="true" />
    <TimestampUrl ParameterType="System.String" Required="true" />
    <TargetFile ParameterType="System.String" Required="true" />
  </ParameterGroup>
  <Task>
    <Using Namespace="System" />
    <Using Namespace="System.Diagnostics" />
    <Using Namespace="System.Text" />
    <Code Type="Fragment" Language="cs">
      <![CDATA[
        var args = string.Format(
            "sign /v /debug /fd SHA256 /tr \"{0}\" /td SHA256 /dlib \"{1}\" /dmdf \"{2}\" \"{3}\"",
            TimestampUrl, DlibPath, MetadataPath, TargetFile);

        Log.LogMessage(MessageImportance.High, "Azure Trusted Signing: {0}", TargetFile);

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var gate = new object();

        var psi = new ProcessStartInfo
        {
            FileName = SignToolExe,
            Arguments = args,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        using (var proc = Process.Start(psi))
        {
            if (proc == null)
            {
                Log.LogError("Failed to launch '{0}'.", SignToolExe);
                Success = false;
            }
            else
            {
                proc.OutputDataReceived += (s, e) => { if (e.Data != null) { lock (gate) { stdout.AppendLine(e.Data); } } };
                proc.ErrorDataReceived  += (s, e) => { if (e.Data != null) { lock (gate) { stderr.AppendLine(e.Data); } } };
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();
                proc.WaitForExit();

                if (stdout.Length > 0) Log.LogMessage(MessageImportance.Normal, stdout.ToString().TrimEnd());
                if (stderr.Length > 0) Log.LogMessage(MessageImportance.High, stderr.ToString().TrimEnd());

                if (proc.ExitCode != 0)
                {
                    var details = (stderr.ToString() + "\n" + stdout.ToString()).Trim();
                    Log.LogError("'{0}' exited with code {1} while signing '{2}'.\n{3}", SignToolExe, proc.ExitCode, TargetFile, details);
                    Success = false;
                }
            }
        }
      ]]>
    </Code>
  </Task>
</UsingTask>

<!-- 1) Sign the exact inner .exe (obj\...\apphost.exe) right before MakeAppx packs it -->
<Target Name="SignExeBeforeMsixPack"
        BeforeTargets="_GenerateAppxPackageFile"
        Condition="'$(Configuration)' != 'Debug' and '$(EnableAzureSigning)' != 'false' and Exists('$(AzureSigningDlibPath)') and Exists('$(AzureSigningMetadataPath)')">
  <PropertyGroup>
    <_ResolvedSignTool>$(AzureSignToolExe)</_ResolvedSignTool>
    <_ResolvedSignTool Condition="'$(_ResolvedSignTool)' == '' and Exists('C:\Program Files (x86)\Windows Kits\10\bin\$(TargetPlatformVersion)\x64\signtool.exe')">C:\Program Files (x86)\Windows Kits\10\bin\$(TargetPlatformVersion)\x64\signtool.exe</_ResolvedSignTool>
    <_ResolvedSignTool Condition="'$(_ResolvedSignTool)' == ''">signtool.exe</_ResolvedSignTool>
  </PropertyGroup>

  <ItemGroup>
    <_ExeToSign Include="@(AppxPackagePayload)"
                Condition="'%(AppxPackagePayload.TargetPath)' == '$(AssemblyName).exe'" />
  </ItemGroup>

  <Error Condition="'@(_ExeToSign)' == ''"
         Text="Could not locate $(AssemblyName).exe in AppxPackagePayload to sign." />

  <RunAzureSignTool SignToolExe="$(_ResolvedSignTool)"
                    DlibPath="$(AzureSigningDlibPath)"
                    MetadataPath="$(AzureSigningMetadataPath)"
                    TimestampUrl="$(AzureSigningTimestampUrl)"
                    TargetFile="%(_ExeToSign.FullPath)" />
</Target>

<!-- 2) Sign the outer .msix right after MakeAppx creates it -->
<Target Name="SignMsixAfterPack"
        AfterTargets="_GenerateAppxPackageFile"
        Condition="'$(Configuration)' != 'Debug' and '$(EnableAzureSigning)' != 'false' and Exists('$(AzureSigningDlibPath)') and Exists('$(AzureSigningMetadataPath)') and Exists('$(AppxPackageOutput)')">
  <PropertyGroup>
    <_ResolvedSignTool>$(AzureSignToolExe)</_ResolvedSignTool>
    <_ResolvedSignTool Condition="'$(_ResolvedSignTool)' == '' and Exists('C:\Program Files (x86)\Windows Kits\10\bin\$(TargetPlatformVersion)\x64\signtool.exe')">C:\Program Files (x86)\Windows Kits\10\bin\$(TargetPlatformVersion)\x64\signtool.exe</_ResolvedSignTool>
    <_ResolvedSignTool Condition="'$(_ResolvedSignTool)' == ''">signtool.exe</_ResolvedSignTool>
  </PropertyGroup>

  <RunAzureSignTool SignToolExe="$(_ResolvedSignTool)"
                    DlibPath="$(AzureSigningDlibPath)"
                    MetadataPath="$(AzureSigningMetadataPath)"
                    TimestampUrl="$(AzureSigningTimestampUrl)"
                    TargetFile="$(AppxPackageOutput)" />
</Target>
```

> [!NOTE]
> **Key packaging gotchas this handles automatically:**
> - **Sign `AppxPackagePayload`, not `bin\...\App.exe`:** In .NET WinUI 3 single-project MSIX builds, `MakeAppx` packs `obj\...\apphost.exe` and renames it to `$(AssemblyName).exe` inside the package. Querying `@(AppxPackagePayload)` signs the exact file `MakeAppx` packs.
> - **Match `signtool.exe` & `dlib` architecture:** Use `x64\signtool.exe` with `x64\Azure.CodeSigning.Dlib.dll` (works for signing `x86`, `x64`, and `ARM64` targets).
> - **Don't name a property `SignToolPath`:** MSBuild's built-in ClickOnce targets already define `$(SignToolPath)` as a directory path.
> - **Avoid `<Exec>` under AppLocker:** `<Exec>` writes a temp `*.exec.cmd` script to `%TEMP%`, which AppLocker script rules block.
> - **Use "No, skip package signing"** in Visual Studio's *Create App Packages → Sideloading* wizard so your custom targets handle both signatures.

### D. Optional Non-Admin Build Variant (`UserOnly`)

To ship a second `.msix` for users without admin rights:
1. In Visual Studio: **Build → Configuration Manager → Active solution configuration → `<New...>`** → name it `UserOnly` (copy from `Release`, keep **Create new project configurations** checked).
2. Add an optimization block in `.csproj` (the .NET SDK only auto-sets `<Optimize>true</Optimize>` when `Configuration` is literally `Release`):
   ```xml
   <PropertyGroup Condition="'$(Configuration)' == 'UserOnly'">
     <Optimize>true</Optimize>
     <EnableUIAccess>false</EnableUIAccess>
     <!-- Add any other properties your project sets only for Release (DefineConstants, NoWarn, DebugType, etc.) -->
   </PropertyGroup>
   ```
   Copying from `Release` in Configuration Manager duplicated the `'$(Configuration)|$(Platform)'=='Release|x64'`-style property groups as `UserOnly|x64` groups, but it cannot carry over settings that the .NET SDK applies only because the configuration is named `Release` (such as `Optimize`). Also check the `.csproj` and any `Directory.Build.props` or publish profiles for other conditions that test for the name `Release`, since they won't apply to `UserOnly`.
   The `<EnableUIAccess>false</EnableUIAccess>` line here is only a backstop. MSBuild evaluates properties top to bottom, so `ApplicationManifest` has already been chosen by the time this block runs. What actually turns UIAccess off for this configuration is the default rule in section B, which sets `EnableUIAccess` to `true` only when the configuration name is exactly `Release`. If you change that rule (for example to `!= 'Debug'`), this block would not switch the manifest back, and you would get `app.manifest` with `uiAccess="true"` packed alongside a stripped `AppxManifest.xml` (`0x80070032` at launch).
3. In **Create App Packages → Select and Configure Packages**, pick `Release` for the UIAccess build or `UserOnly` for the standard-user build. Both share the same Package Family Name (preserving user settings if someone switches later).

---

## 4. Verifying `UIAccess=1`

- **Quick GUI check:** Open Sysinternals **Process Explorer** (as admin) → View → Select Columns → Process Image → check **UI Access** (and **Integrity Level**). You should see `True` and `High` (for admin users) or `Medium Plus` (for standard users).
- **Programmatic check:** Query `GetTokenInformation` with `TokenUIAccess` (`26`) → `1` and `TokenIntegrityLevel` (`25`) → `0x3000` (High) or `0x2010` (Medium-Plus).

---

## 5. Summary

> **What actually got `uiAccess="true"` working in a sideloaded MSIX app (WinUI 3 / .NET 9):**
>
> 1. **Both manifests need it:** `<rescap:Capability Name="uiAccess" />` in `Package.appxmanifest` **and** `<requestedExecutionLevel level="asInvoker" uiAccess="true" />` in the embedded Win32 `app.manifest`.
> 2. **Both the inner `.exe` AND outer `.msix` must be signed** (this is what trips almost everyone up):
>    - If you only sign the `.msix`, Windows fails launch with the misleading Event ID `205` / `0x8007202B` (`Microsoft-Windows-AppModel-Runtime/Admin`).
>    - For third-party sideloaded packages, `appinfo.dll` falls back to verifying the **inner executable's** Authenticode signature via `consent.exe` rather than trusting the outer `.msix` signature alone.
>    - Note for .NET single-project MSIX builds: `MakeAppx` packs `obj\...\apphost.exe` (renamed to `YourApp.exe` inside the package), so hook `BeforeTargets="_GenerateAppxPackageFile"` and sign the item in `@(AppxPackagePayload)` where `%(TargetPath) == '$(AssemblyName).exe'`, then sign `$(AppxPackageOutput)` in `AfterTargets="_GenerateAppxPackageFile"`.
> 3. **Install requires Admin once, runtime does not:** Windows enforces an install-time security check for `<rescap:Capability Name="uiAccess" />` (`0x80070005` for non-admin installs unless Microsoft's internal `.sccd` is present). Once installed, the app launches normally with **no UAC prompt** and receives `TokenUIAccess = 1` (verified via `GetTokenInformation(TokenUIAccess)` / Process Explorer).
> 4. **Keep F5 Debug working:** Strip `uiAccess` from both manifests in `Debug` builds (using a conditional `ApplicationManifest` + an `AfterGenerateAppxManifest` MSBuild target), since unsigned Debug deployments can't launch with `uiAccess`.
> 5. **Other limitations:** `uiAccess` is a restricted capability, so a Microsoft Store submission needs Microsoft's approval (sideloading doesn't). Decompiling Windows components also suggests UIAccess may not work when Administrator Protection is enabled; I haven't found Microsoft documentation of this.