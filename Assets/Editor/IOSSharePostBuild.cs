#if UNITY_IOS
using System.IO;
using UnityEditor;
using UnityEditor.Callbacks;
using UnityEditor.iOS.Xcode;
using UnityEditor.iOS.Xcode.Extensions;
using UnityEngine;

/// <summary>
/// Sets up "Share to XR Wall Art" in the exported Xcode project:
///
///  - adds a Share Extension target (source in Assets/Plugins/iOS/ShareExtension~), so the app
///    shows up in the iOS Share menu for pictures and links;
///  - puts the app and the extension in the same App Group, the shared folder the extension uses
///    to hand the picture to the app;
///  - registers the URL scheme the extension uses to open the app;
///  - adds the "save to Photos" usage text needed by the clean wall photo feature.
///
/// Everything is derived from the bundle identifier, so changing it in Player Settings is enough.
/// Signing: the extension is a second target, so it needs the same Team as the app. If a Team is
/// set in Player Settings it is copied over; otherwise pick it in Xcode for BOTH targets
/// (Unity-iPhone and WallArtShare) under Signing &amp; Capabilities.
/// </summary>
public static class IOSSharePostBuild
{
    public const string ExtensionName = "WallArtShare";
    const string k_SourceFolder = "Assets/Plugins/iOS/ShareExtension~";
    const string k_PhotoAddUsage = "Save photos of your wall with the pictures you placed.";

    public static string BundleId => PlayerSettings.GetApplicationIdentifier(UnityEditor.Build.NamedBuildTarget.iOS);
    public static string AppGroup => "group." + BundleId;

    /// <summary>URL scheme that opens the app, e.g. "xrwallart" for com.lain21.xrwallart.</summary>
    public static string UrlScheme
    {
        get
        {
            string id = BundleId;
            string last = id.Substring(id.LastIndexOf('.') + 1).ToLowerInvariant();
            var scheme = new System.Text.StringBuilder();
            foreach (char c in last)
                if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')) scheme.Append(c);
            return scheme.Length > 0 && char.IsLetter(scheme[0]) ? scheme.ToString() : "wallart" + scheme;
        }
    }

    [PostProcessBuild(200)]
    public static void OnPostprocessBuild(BuildTarget target, string pathToBuiltProject)
    {
        if (target != BuildTarget.iOS) return;

        UpdateAppInfoPlist(pathToBuiltProject);

        string projectPath = PBXProject.GetPBXProjectPath(pathToBuiltProject);
        var project = new PBXProject();
        project.ReadFromFile(projectPath);

        string mainTarget = project.GetUnityMainTargetGuid();
        string extensionTarget = project.TargetGuidByName(ExtensionName);
        string mainEntitlements = project.GetBuildPropertyForAnyConfig(mainTarget, "CODE_SIGN_ENTITLEMENTS");
        if (string.IsNullOrEmpty(mainEntitlements)) mainEntitlements = "Unity-iPhone.entitlements";

        if (string.IsNullOrEmpty(extensionTarget))
        {
            extensionTarget = AddExtensionTarget(project, mainTarget, pathToBuiltProject);
        }
        else
        {
            // Building again into the same folder: the target exists, just refresh its files
            CopyExtensionFiles(pathToBuiltProject);
        }

        project.WriteToFile(projectPath);

        // App Groups for both targets (writes the .entitlements files and turns the capability on)
        string extensionEntitlements = ExtensionName + "/" + ExtensionName + ".entitlements";
        AddAppGroup(projectPath, mainEntitlements, mainTarget);
        AddAppGroup(projectPath, extensionEntitlements, extensionTarget);
    }

    static void UpdateAppInfoPlist(string pathToBuiltProject)
    {
        string plistPath = Path.Combine(pathToBuiltProject, "Info.plist");
        var plist = new PlistDocument();
        plist.ReadFromFile(plistPath);
        PlistElementDict root = plist.root;

        // Read by WallArtNative.mm to find the shared folder
        root.SetString("WallArtAppGroup", AppGroup);
        root.SetString("NSPhotoLibraryAddUsageDescription", k_PhotoAddUsage);

        // URL scheme the share extension uses to bring the app to the front
        PlistElementArray urlTypes = root["CFBundleURLTypes"] != null
            ? root["CFBundleURLTypes"].AsArray()
            : root.CreateArray("CFBundleURLTypes");
        bool hasScheme = false;
        foreach (PlistElement element in urlTypes.values)
        {
            PlistElementDict dict = element.AsDict();
            if (dict == null || dict["CFBundleURLSchemes"] == null) continue;
            foreach (PlistElement scheme in dict["CFBundleURLSchemes"].AsArray().values)
                if (scheme.AsString() == UrlScheme) hasScheme = true;
        }
        if (!hasScheme)
        {
            PlistElementDict urlType = urlTypes.AddDict();
            urlType.SetString("CFBundleURLName", BundleId);
            urlType.SetString("CFBundleTypeRole", "Viewer");
            urlType.CreateArray("CFBundleURLSchemes").AddString(UrlScheme);
        }

        plist.WriteToFile(plistPath);
    }

    static string AddExtensionTarget(PBXProject project, string mainTarget, string pathToBuiltProject)
    {
        CopyExtensionFiles(pathToBuiltProject);

        string plistRelative = ExtensionName + "/Info.plist";
        string target = project.AddAppExtension(mainTarget, ExtensionName, BundleId + ".share", plistRelative);

        string source = project.AddFile(ExtensionName + "/ShareViewController.m", ExtensionName + "/ShareViewController.m");
        project.AddFileToBuild(target, source);
        project.AddFile(plistRelative, plistRelative);

        project.AddFrameworkToProject(target, "UIKit.framework", false);
        project.AddFrameworkToProject(target, "ImageIO.framework", false);
        project.AddFrameworkToProject(target, "CoreGraphics.framework", false);

        project.SetBuildProperty(target, "CLANG_ENABLE_OBJC_ARC", "YES");
        project.SetBuildProperty(target, "CLANG_ENABLE_MODULES", "YES");
        project.SetBuildProperty(target, "APPLICATION_EXTENSION_API_ONLY", "YES");
        project.SetBuildProperty(target, "SKIP_INSTALL", "YES");
        project.SetBuildProperty(target, "TARGETED_DEVICE_FAMILY", "1,2");
        project.SetBuildProperty(target, "IPHONEOS_DEPLOYMENT_TARGET",
            string.IsNullOrEmpty(PlayerSettings.iOS.targetOSVersionString) ? "15.0" : PlayerSettings.iOS.targetOSVersionString);
        project.SetBuildProperty(target, "ARCHS", "arm64");

        // Sign like the app
        string team = project.GetBuildPropertyForAnyConfig(mainTarget, "DEVELOPMENT_TEAM");
        if (string.IsNullOrEmpty(team)) team = PlayerSettings.iOS.appleDeveloperTeamID;
        if (!string.IsNullOrEmpty(team)) project.SetBuildProperty(target, "DEVELOPMENT_TEAM", team);
        project.SetBuildProperty(target, "CODE_SIGN_STYLE", "Automatic");

        return target;
    }

    static void CopyExtensionFiles(string pathToBuiltProject)
    {
        string destination = Path.Combine(pathToBuiltProject, ExtensionName);
        Directory.CreateDirectory(destination);

        File.Copy(Path.Combine(k_SourceFolder, "ShareViewController.m"),
            Path.Combine(destination, "ShareViewController.m"), true);

        // The extension must carry the same version as the app, and needs to know the App Group
        // and URL scheme at runtime
        var plist = new PlistDocument();
        plist.ReadFromFile(Path.Combine(k_SourceFolder, "Info.plist"));
        plist.root.SetString("CFBundleShortVersionString", PlayerSettings.bundleVersion);
        plist.root.SetString("CFBundleVersion", PlayerSettings.iOS.buildNumber);
        plist.root.SetString("WallArtAppGroup", AppGroup);
        plist.root.SetString("WallArtURLScheme", UrlScheme);
        plist.WriteToFile(Path.Combine(destination, "Info.plist"));
    }

    static void AddAppGroup(string projectPath, string entitlementsPath, string targetGuid)
    {
        var capabilities = new ProjectCapabilityManager(projectPath, entitlementsPath, null, targetGuid);
        capabilities.AddAppGroups(new[] { AppGroup });
        capabilities.WriteToFile();
    }
}
#endif
