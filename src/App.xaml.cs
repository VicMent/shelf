using System.Windows;

namespace Shelf;

public partial class App : Application
{
    static Mutex? single;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Two copies could clean up each other's running move.
        string name = "Shelf-single-instance";
#if DEBUG
        if (Environment.GetEnvironmentVariable("SHELF_PLACES") != null) name += "-test"; // dummy folders only, so it can run next to the real one
#endif
        single = new Mutex(true, name, out bool first);
        if (!first) { MessageBox.Show("Shelf is already open.", "Shelf"); Shutdown(); return; }
        base.OnStartup(e);
    }
}
