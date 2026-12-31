using System;
using Godot;
using STS2Mobile.Launcher.Components;
using STS2Mobile.Steam;

namespace STS2Mobile.Launcher.Sections;

// Shows the selected Steam branch and requests a switch when tapped.
public class BranchSection : VBoxContainer
{
    public event Action SwitchRequested;

    private readonly StyledButton _button;

    public BranchSection(float scale)
    {
        Visible = false;

        _button = new StyledButton("", scale, fontSize: 14, height: 44);
        _button.Pressed += () => SwitchRequested?.Invoke();
        AddChild(_button);
    }

    public void ShowBranch(string branch)
    {
        _button.Text = $"Game Branch: {GameBranch.DisplayName(branch)}";
        Visible = true;
    }

    public void SetDisabled(bool disabled) => _button.Disabled = disabled;
}
