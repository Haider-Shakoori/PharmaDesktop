using CommunityToolkit.Mvvm.ComponentModel;

namespace BusinessOS.Pharmacy.Desktop.Administration;

public sealed partial class AccessControlViewModel : ObservableObject
{
    public AccessControlViewModel(string sectionTitle, string description)
    {
        SectionTitle = sectionTitle;
        Description = description;
    }

    public string SectionTitle { get; }
    public string Description { get; }
}
