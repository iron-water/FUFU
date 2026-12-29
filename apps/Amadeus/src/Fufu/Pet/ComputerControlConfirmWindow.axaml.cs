using Avalonia.Controls;

namespace FuFuCode.Fufu.Pet;

/// <summary>One-time explicit consent before screen capture and real input are made available.</summary>
public sealed partial class ComputerControlConfirmWindow : Window
{
    private readonly Action _enabled;

    public ComputerControlConfirmWindow(Action enabled)
    {
        _enabled = enabled;
        InitializeComponent();
        CancelButton.Click += (_, _) => Close();
        EnableButton.Click += (_, _) =>
        {
            _enabled();
            Close();
        };
    }
}
