namespace UDM13.Client;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();

        // STT 5 (WinForms GUI) sẽ gắn form chính tại đây, ví dụ:
        // Application.Run(new UI.MainForm());
    }
}
