namespace PCL;

public partial class PageLanLeft
{
    public MyPageRight PageRight { get; }

    public PageLanLeft(bool initialBedrock)
    {
        InitializeComponent();
        AnimatedControl = PanItem;
        var (view, selectEdition) = LegacyShellHost.CreateLobby(initialBedrock);
        PageRight = new MyPageRight { Child = view };

        (initialBedrock ? ItemBedrock : ItemJava).SetChecked(true, false, false);
        ItemJava.Check += (_, _) => selectEdition(false);
        ItemBedrock.Check += (_, _) => selectEdition(true);
    }
}
