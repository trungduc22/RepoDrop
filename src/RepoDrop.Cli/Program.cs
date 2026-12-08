using System.Text;
using RepoDrop.Cli;

Console.OutputEncoding = Encoding.UTF8;

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

return await CliRunner.ExecuteAsync(args, Console.Out, Console.Error, cts.Token);
