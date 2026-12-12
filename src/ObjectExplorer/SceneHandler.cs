using UnityEngine.SceneManagement;

#nullable enable

namespace UnityExplorer.ObjectExplorer;

public static class SceneHandler
{
    /// <summary>The currently inspected Scene.</summary>
    public static Scene? SelectedScene
    {
        get => selectedScene;
        internal set
        {
            if (selectedScene.HasValue && selectedScene == value)
            {
                return;
            }
            if (!value.HasValue)
            {
                return;
            }
            selectedScene = value;
            OnInspectedSceneChanged?.Invoke(selectedScene.Value);
        }
    }
    private static Scene? selectedScene;

    /// <summary>The GameObjects in the currently inspected scene.</summary>
    public static IEnumerable<GameObject> CurrentRootObjects { get; private set; } = new GameObject[0];

    /// <summary>All currently loaded Scenes.</summary>
    public static List<Scene> LoadedScenes { get; private set; } = new();
    //private static HashSet<Scene> previousLoadedScenes;

    /// <summary>The names of all scenes in the build settings, if they could be retrieved.</summary>
    public static List<string> AllSceneNames { get; private set; } = new();

    /// <summary>Invoked when the currently inspected Scene changes. The argument is the new scene.</summary>
    public static event Action<Scene>? OnInspectedSceneChanged;

    /// <summary>Invoked whenever the list of currently loaded Scenes changes. The argument contains all loaded scenes after the change.</summary>
    public static event Action<List<Scene>>? OnLoadedScenesUpdated;

    /// <summary>Generally will be 2, unless DontDestroyExists == false, then this will be 1.</summary>
    internal static int DefaultSceneCount => 1 + (DontDestroyExists ? 1 : 0);

    /// <summary>Whether or not we are currently inspecting the "HideAndDontSave" asset scene.</summary>
    public static bool InspectingAssetScene => SelectedScene.HasValue && SceneCompat.IsAssetScene(SelectedScene.Value);

    /// <summary>Whether or not we successfuly retrieved the names of the scenes in the build settings.</summary>
    public static bool WasAbleToGetScenesInBuild { get; private set; }

    /// <summary>Whether or not the "DontDestroyOnLoad" scene exists in this game.</summary>
    public static bool DontDestroyExists { get; private set; }

    private const string dontDestroyName = "DontDestroyOnLoad";

    internal static void Init()
    {
        // Check if the game has "DontDestroyOnLoad".
        //
        // The loaded-scene scan is the reliable check: Unity 6.7 no longer answers the synthetic
        // DontDestroyOnLoad handle with a name, and the scene only exists once something has called
        // DontDestroyOnLoad. The handle lookup stays as a fallback for versions without the scan.
        DontDestroyExists = HasDontDestroyScene();

        // Try to get all scenes in the build settings. This may not work.
        try
        {
            Type sceneUtil = ReflectionUtility.GetTypeByName("UnityEngine.SceneManagement.SceneUtility");
            if (sceneUtil == null)
            {
                throw new Exception("This version of Unity does not ship with the 'SceneUtility' class, or it was not unstripped.");
            }

            MethodInfo? method = sceneUtil.GetMethod("GetScenePathByBuildIndex", ReflectionUtility.FLAGS);
            int sceneCount = SceneManager.sceneCountInBuildSettings;
            for (int i = 0; i < sceneCount; i++)
            {
                string? scenePath = (string?)method?.Invoke(null, [ i ]);
                if (string.IsNullOrEmpty(scenePath))
                {
                    continue;
                }
                AllSceneNames.Add(scenePath!);
            }

            WasAbleToGetScenesInBuild = true;
        }
        catch (Exception ex)
        {
            WasAbleToGetScenesInBuild = false;
            ExplorerCore.LogWarning($"Unable to generate list of all Scenes in the build: {ex}");
        }
    }

    /// <summary>
    /// Whether a "DontDestroyOnLoad" scene is currently loaded. Scans the loaded scenes first and
    /// falls back to <c>Scene.GetNameInternal(-12)</c>, which Unity 6.7 no longer implements for the
    /// synthetic handle.
    /// </summary>
    private static bool HasDontDestroyScene()
    {
#pragma warning disable CS0618 // The only API that lists the DontDestroyOnLoad scene.
        try
        {
            return SceneManager.GetAllScenes().Any(s => s.name == dontDestroyName);
        }
        catch
        {
            // Fall through to the reflected handle lookup.
        }
#pragma warning restore CS0618

        try
        {
            Type? sceneType = ReflectionUtility.GetTypeByName("UnityEngine.SceneManagement.Scene");
            MethodInfo? method = sceneType?.GetMethod("GetNameInternal", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (method == null)
            {
                return false;
            }

            ParameterInfo[] parameters = method.GetParameters();
            if (parameters.Length != 1)
            {
                return false;
            }

            object arg = SceneCompat.FromInt(parameters[0].ParameterType, -12);
            return (string?)method.Invoke(null, new[] { arg }) == dontDestroyName;
        }
        catch
        {
            return false;
        }
    }

    internal static void Update()
    {
        // A "DontDestroyOnLoad" scene can be created after startup, so keep looking until it shows
        // up. The scan allocates, so only retry occasionally.
        if (!DontDestroyExists && Time.frameCount % 120 == 0)
        {
            DontDestroyExists = HasDontDestroyScene();
        }

        // Inspected scene will exist if it's DontDestroyOnLoad or HideAndDontSave
        bool inspectedExists =
            SelectedScene.HasValue
            && ((DontDestroyExists && SceneCompat.IsDontDestroyScene(SelectedScene.Value))
                || SceneCompat.IsAssetScene(SelectedScene.Value));

        LoadedScenes.Clear();

        for (int i = 0; i < SceneManager.sceneCount; i++)
        {
            Scene scene = SceneManager.GetSceneAt(i);
            if (scene == default || !scene.isLoaded || !scene.IsValid())
            {
                continue;
            }

            // If we have not yet confirmed inspectedExists, check if this scene is our currently inspected one.
            if (!inspectedExists && scene == SelectedScene)
            {
                inspectedExists = true;
            }

            LoadedScenes.Add(scene);
        }

        if (DontDestroyExists)
        {
            LoadedScenes.Add(SceneCompat.CreateScene(-12));
        }
        LoadedScenes.Add(SceneCompat.CreateScene(-1));

        // Default to first scene if none selected or previous selection no longer exists.
        if (!inspectedExists)
        {
            SelectedScene = LoadedScenes.First();
        }

        // Notify on the list changing at all
        OnLoadedScenesUpdated?.Invoke(LoadedScenes);

        // Finally, update the root objects list.
        if (SelectedScene.HasValue && SelectedScene.Value.IsValid())
        {
            CurrentRootObjects = RuntimeHelper.GetRootGameObjects(SelectedScene.Value);
        }
        else
        {
            UnityEngine.Object[] allObjects = RuntimeHelper.FindObjectsOfTypeAll(typeof(GameObject));
            List<GameObject> objects = new();
            foreach (UnityEngine.Object obj in allObjects)
            {
                GameObject? go = obj.TryCast<GameObject>();
                if (go != null &&
                    go.transform != null &&
                    go.transform.parent == null && 
                    !go.scene.IsValid())
                {
                    objects.Add(go);
                }
            }
            CurrentRootObjects = objects;
        }
    }
}
