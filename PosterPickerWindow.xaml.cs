using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;

namespace PlexMatchGenerator;

public partial class PosterPickerWindow : Window
{
    public ObservableCollection<PosterSearchResult> Posters { get; }
    public PosterSearchResult? SelectedPoster => PostersList.SelectedItem as PosterSearchResult;

    public PosterPickerWindow(string itemTitle, IEnumerable<PosterSearchResult> posters)
    {
        InitializeComponent();
        Posters = new ObservableCollection<PosterSearchResult>(posters);
        DataContext = this;
        HeadingText.Text = $"Choose a poster for {itemTitle}";
        CountText.Text = $"{Posters.Count} poster(s) found on ThePosterDB.";
    }

    private void PostersList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UsePosterButton.IsEnabled = PostersList.SelectedItem is PosterSearchResult;

    private void UsePoster_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedPoster is null) return;
        DialogResult = true;
    }
}
