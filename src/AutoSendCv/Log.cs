namespace AutoSendCv;

/// <summary>Log no stderr com data e hora, uma linha por evento, como o pacote log do Go.</summary>
public static class Log
{
    public static void Print(string message) =>
        Console.Error.WriteLine($"{DateTime.Now:yyyy/MM/dd HH:mm:ss} {message}");
}
