using SIQuester.ViewModel.Model;

namespace SIQuester.ViewModel.Contracts;

/// <summary>
/// Defines platform-specific logic.
/// </summary>
public interface IPlatformService
{
    string[] FontFamilies { get; }

    void ShowHelp();

    void ShowErrorMessage(string message);

    void ShowSelectOptionDialog(string message, params UserOption[] options);
}
