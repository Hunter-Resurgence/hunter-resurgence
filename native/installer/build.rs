//! The exe's icon, version details and manifest. The version is `INSTALLER_VERSION` (the tag's, .github/workflows/installer.yml), 0.0.0 in a local build.

const MANIFEST: &str = r#"<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<assembly xmlns="urn:schemas-microsoft-com:asm.v1" manifestVersion="1.0">
  <dependency><dependentAssembly><assemblyIdentity type="win32" name="Microsoft.Windows.Common-Controls" version="6.0.0.0" processorArchitecture="*" publicKeyToken="6595b64144ccf1df" language="*"/></dependentAssembly></dependency>
  <trustInfo xmlns="urn:schemas-microsoft-com:asm.v3"><security><requestedPrivileges><requestedExecutionLevel level="asInvoker" uiAccess="false"/></requestedPrivileges></security></trustInfo>
  <compatibility xmlns="urn:schemas-microsoft-com:compatibility.v1"><application><supportedOS Id="{8e0f7a12-bfb3-4fe8-b9a5-48fd50a15a9a}"/></application></compatibility>
  <application xmlns="urn:schemas-microsoft-com:asm.v3"><windowsSettings>
    <dpiAwareness xmlns="http://schemas.microsoft.com/SMI/2016/WindowsSettings">PerMonitorV2</dpiAwareness>
    <longPathAware xmlns="http://schemas.microsoft.com/SMI/2016/WindowsSettings">true</longPathAware>
  </windowsSettings></application>
</assembly>
"#;

fn main() {
    println!("cargo:rerun-if-env-changed=INSTALLER_VERSION");
    println!("cargo:rerun-if-changed=build.rs");
    let icon = "../../src/Launcher/wwwroot/favicon.ico";
    println!("cargo:rerun-if-changed={icon}");

    let version = match std::env::var("INSTALLER_VERSION") {
        Ok(v) if !v.is_empty() => v,
        _ => "0.0.0".into(),
    };
    let parts: Vec<u64> = version
        .split('.')
        .map(|p| {
            p.parse::<u16>()
                .expect("INSTALLER_VERSION is not MAJOR.MINOR.PATCH")
                .into()
        })
        .collect();
    let [major, minor, patch] = parts[..] else {
        panic!("INSTALLER_VERSION is not MAJOR.MINOR.PATCH")
    };
    let number = major << 48 | minor << 32 | patch << 16;

    winresource::WindowsResource::new()
        .set_icon(icon)
        .set_manifest(MANIFEST)
        .set_version_info(winresource::VersionInfo::FILEVERSION, number)
        .set_version_info(winresource::VersionInfo::PRODUCTVERSION, number)
        .set("FileVersion", &version)
        .set("ProductVersion", &version)
        .set("CompanyName", "Hunter Resurgence")
        .set("ProductName", "Hunter Resurgence")
        .set("FileDescription", "Hunter Resurgence installer")
        .set("InternalName", "HunterResurgence-Installer")
        .set("OriginalFilename", "HunterResurgence-Installer.exe")
        .set(
            "LegalCopyright",
            "Hunter Resurgence © yinyin99, GNU AGPL-3.0",
        )
        .compile()
        .expect("the resources do not compile: is the Windows SDK installed?");

    // the exe is opened from the Downloads folder: Windows must take the DLLs it imports from System32 only, never from beside it (LOAD_LIBRARY_SEARCH_SYSTEM32)
    println!("cargo:rustc-link-arg=/DEPENDENTLOADFLAG:0x800");
}
