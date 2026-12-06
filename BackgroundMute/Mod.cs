using MelonLoader;
using UnityEngine;
[assembly: MelonInfo(typeof(BackgroundMute.Mod), "BackgroundMute", "1.0.0", "reed")]
[assembly: MelonGame("PeroPeroGames", "MuseDash")]
namespace BackgroundMute;

public sealed class Mod : MelonMod
{
    private bool muted;
    private float foregroundVolume;
    private Il2CppSystem.Action<bool>? focusHandler;

    public override void OnInitializeMelon()
    {
        focusHandler = (System.Action<bool>)OnFocus;
        Application.focusChanged += focusHandler;
    }

    public override void OnLateUpdate() => OnFocus(Application.isFocused);

    private void OnFocus(bool focused)
    {
        if (!focused)
        {
            float volume = AudioListener.volume;
            if (!muted || volume != 0)
            {
                foregroundVolume = volume;
                AudioListener.volume = 0;
                if (!muted) MelonLogger.Msg($"后台静音，当前音量 {AudioListener.volume:F2}");
                muted = true;
            }
        }
        else if (muted)
        {
            AudioListener.volume = foregroundVolume;
            muted = false;
            MelonLogger.Msg($"已恢复前台音量 {AudioListener.volume:F2}");
        }
    }

    public override void OnDeinitializeMelon()
    {
        if (focusHandler != null) Application.focusChanged -= focusHandler;
        OnFocus(true);
    }
}
