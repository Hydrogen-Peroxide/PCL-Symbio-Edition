using System.Windows;
using PCL.Core.Model.Tools.News;

namespace PCL;

public partial class NewsContentView : WorkspacePage
{
    public NewsContentView()
    {
        InitializeComponent();
    }

    internal FrameworkElement? FindArticle(NewsItem article) =>
        Articles.ItemContainerGenerator.ContainerFromItem(article) as FrameworkElement;
}
