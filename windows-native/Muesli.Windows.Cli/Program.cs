using System.Globalization;
using System.Text;
using Muesli.Windows.Cli;

// The same output on every machine, whatever its regional settings.
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;

// Bytes, not Console.Out: the console's own encoding would turn the output into the active code
// page, and a caller reading a pipe must get the same UTF-8 in every shell.
using var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { NewLine = "\n" };
var exitCode = CliApp.Run(args, stdout, CliHost.FromProcess());
stdout.Flush();
return exitCode;
