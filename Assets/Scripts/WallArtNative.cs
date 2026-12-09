using System;
using System.Runtime.InteropServices;
using UnityEngine;

/// <summary>
/// Lets the user choose a picture from their photo library.
///
/// iOS: opens the system photo picker (see Assets/Plugins/iOS/WallArtNative.mm). The picker needs
/// no photo-library permission. The result is the path of a temporary JPEG, already rotated
/// upright and downscaled to <see cref="MaxPixelSize"/>.
/// Editor: opens a file dialog so the flow can be tested on a computer.
/// </summary>
public static class NativePhotoPicker
{
    /// <summary>Longest side of an imported picture, in pixels.</summary>
    public const int MaxPixelSize = 1600;

    static Action<string, string> s_Callback;

    public static bool IsSupported
    {
        get
        {
#if UNITY_EDITOR || UNITY_IOS
            return true;
#else
            return false;
#endif
        }
    }

    public static bool IsBusy => s_Callback != null;

    /// <summary>
    /// Opens the picker. <paramref name="onDone"/> receives (path, error): a path when a picture
    /// was chosen, an error message when something failed, and (null, null) when cancelled.
    /// </summary>
    public static void PickImage(Action<string, string> onDone)
    {
        if (s_Callback != null) return;

#if UNITY_EDITOR
        string path = UnityEditor.EditorUtility.OpenFilePanel("Choose a picture", "", "png,jpg,jpeg");
        onDone?.Invoke(string.IsNullOrEmpty(path) ? null : path, null);
#elif UNITY_IOS
        s_Callback = onDone;
        PhotoPickerReceiver.Ensure();
        WallArt_PickImage(PhotoPickerReceiver.ObjectName, nameof(PhotoPickerReceiver.OnImagePicked), MaxPixelSize);
#else
        onDone?.Invoke(null, "Adding your own pictures is only available on iPhone for now");
#endif
    }

    internal static void Complete(string message)
    {
        Action<string, string> callback = s_Callback;
        s_Callback = null;
        if (callback == null) return;

        if (string.IsNullOrEmpty(message)) callback(null, null);
        else if (message.StartsWith("error:")) callback(null, message.Substring("error:".Length));
        else callback(message, null);
    }

#if UNITY_IOS && !UNITY_EDITOR
    [DllImport("__Internal")]
    static extern void WallArt_PickImage(string gameObjectName, string callbackName, int maxPixelSize);
#endif
}

/// <summary>Receives the native picker's UnitySendMessage callback.</summary>
public class PhotoPickerReceiver : MonoBehaviour
{
    public const string ObjectName = "WallArtPhotoPickerReceiver";
    static PhotoPickerReceiver s_Instance;

    public static void Ensure()
    {
        if (s_Instance != null) return;
        var go = new GameObject(ObjectName);
        DontDestroyOnLoad(go);
        s_Instance = go.AddComponent<PhotoPickerReceiver>();
    }

    // Called from native code
    public void OnImagePicked(string message)
    {
        NativePhotoPicker.Complete(message);
    }

    // Called from native code
    public void OnPhotoSaved(string message)
    {
        NativePhotoSaver.Complete(message);
    }
}

/// <summary>
/// Pictures sent to the app from the iOS Share menu.
///
/// The share extension (Assets/Plugins/iOS/ShareExtension~) saves each shared picture, already
/// upright and downscaled, into a folder the app and the extension share. This class takes them
/// out of that folder. Elsewhere it is always empty; use <see cref="SharedImageInbox.Receive"/>
/// to simulate a shared picture in the Editor.
/// </summary>
public static class NativeShareInbox
{
    /// <summary>Number of shared pictures waiting to be picked up.</summary>
    public static int PendingCount
    {
        get
        {
#if UNITY_IOS && !UNITY_EDITOR
            return WallArt_SharedImageCount();
#else
            return 0;
#endif
        }
    }

    /// <summary>
    /// Takes the oldest waiting picture. Returns the path of a temporary JPEG the caller should
    /// delete after use, or null when nothing is waiting.
    /// </summary>
    public static string TakeNext()
    {
#if UNITY_IOS && !UNITY_EDITOR
        return WallArt_TakeSharedImage();
#else
        return null;
#endif
    }

#if UNITY_IOS && !UNITY_EDITOR
    [DllImport("__Internal")]
    static extern int WallArt_SharedImageCount();

    [DllImport("__Internal")]
    static extern string WallArt_TakeSharedImage();
#endif
}

/// <summary>
/// Saves an image file to the user's photo library (iPhone). In the Editor and on other
/// platforms the file is copied to a "Photos" folder in the app's data folder instead.
/// </summary>
public static class NativePhotoSaver
{
    static Action<string> s_Callback;

    public static bool IsBusy => s_Callback != null;

    /// <summary><paramref name="onDone"/> receives null on success, or a message to show the user.</summary>
    public static void Save(string imagePath, Action<string> onDone)
    {
        if (s_Callback != null)
        {
            onDone?.Invoke("Still saving the last photo");
            return;
        }

#if UNITY_IOS && !UNITY_EDITOR
        s_Callback = onDone;
        PhotoPickerReceiver.Ensure();
        WallArt_SaveImageToPhotos(imagePath, PhotoPickerReceiver.ObjectName, nameof(PhotoPickerReceiver.OnPhotoSaved));
#else
        try
        {
            string folder = System.IO.Path.Combine(Application.persistentDataPath, "Photos");
            System.IO.Directory.CreateDirectory(folder);
            string destination = System.IO.Path.Combine(folder, System.IO.Path.GetFileName(imagePath));
            System.IO.File.Copy(imagePath, destination, true);
            Debug.Log("NativePhotoSaver: saved " + destination);
            onDone?.Invoke(null);
        }
        catch (Exception e)
        {
            onDone?.Invoke(e.Message);
        }
#endif
    }

    internal static void Complete(string message)
    {
        Action<string> callback = s_Callback;
        s_Callback = null;
        if (callback == null) return;

        if (message != null && message.StartsWith("error:")) callback(message.Substring("error:".Length));
        else callback(null);
    }

#if UNITY_IOS && !UNITY_EDITOR
    [DllImport("__Internal")]
    static extern void WallArt_SaveImageToPhotos(string path, string gameObjectName, string callbackName);
#endif
}

/// <summary>Short taps of haptic feedback (iPhone only; does nothing elsewhere).</summary>
public static class Haptics
{
    public static void Light() { Play(0); }
    public static void Medium() { Play(1); }
    public static void Success() { Play(2); }

    static void Play(int style)
    {
#if UNITY_IOS && !UNITY_EDITOR
        WallArt_Haptic(style);
#endif
    }

#if UNITY_IOS && !UNITY_EDITOR
    [DllImport("__Internal")]
    static extern void WallArt_Haptic(int style);
#endif
}
