namespace EllesonWireless;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        using var instance = new Mutex(true, @"Local\EllesonWirelessPhoneControl", out var first);
        ApplicationConfiguration.Initialize();
        if (!first)
        {
            MessageBox.Show("Elleson Wireless is already open.", "Elleson Wireless");
            return;
        }
        try
        {
            var tools = new AndroidTools();
            Application.Run(new Dashboard(tools, args.Contains("--verify-usb")));
        }
        catch (Exception error)
        {
            MessageBox.Show(error.Message, "Elleson Wireless", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
