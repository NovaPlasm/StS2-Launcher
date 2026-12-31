using Godot;

namespace STS2Mobile.Launcher.Components;

public class StyledLineEdit : LineEdit
{
    public StyledLineEdit(string placeholder, float scale, bool secret = false)
    {
        PlaceholderText = placeholder;
        Secret = secret;
        // Secret only masks the drawn text. Without the password keyboard type Android
        // treats this as ordinary text, so keyboard apps may learn, suggest and sync it.
        if (secret)
            VirtualKeyboardType = VirtualKeyboardTypeEnum.Password;
        CustomMinimumSize = new Vector2(0, (int)(38 * scale));
        AddThemeFontSizeOverride("font_size", (int)(14 * scale));
        ContextMenuEnabled = true;
        ShortcutKeysEnabled = true;
        SelectAllOnFocus = true;
    }
}
