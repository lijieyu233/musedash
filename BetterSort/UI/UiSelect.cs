using UnityEngine.EventSystems;

namespace BetterSort.UI;

/// <summary>
/// UGUI 选中态工具:v0.6.12 发现关键 bug——玩家点过某个按钮后,该按钮保持
/// EventSystem 选中态;之后玩家按<b>回车</b>想进歌时,UGUI 的 Submit 会把回车
/// 路由给这个按钮再点一次(表现为:达成率↓ 点过后按回车,排序翻转成 ↑ 且进错歌)。
/// 所有 mod 按钮的 onClick 处理完都应调用 <see cref="Deselect"/> 清掉选中态。
/// </summary>
internal static class UiSelect
{
    public static void Deselect()
    {
        try
        {
            var es = EventSystem.current;
            if (es != null) es.SetSelectedGameObject(null);
        }
        catch
        {
            // EventSystem 未就绪时忽略
        }
    }
}
