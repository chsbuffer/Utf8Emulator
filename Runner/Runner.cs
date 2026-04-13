#:property TargetFramework=net48
#:property PublishAot=false
#:property LangVersion=latest
#:property PlatformTarget=x64

using System.Runtime.InteropServices;
using System.Globalization;

[DllImport("kernel32.dll")]
static extern uint GetACP();

[DllImport("kernel32.dll")]
static extern uint GetOEMCP();

Console.WriteLine($"CultureInfo.CurrentCulture      = {CultureInfo.CurrentCulture}");
Console.WriteLine($"CultureInfo.CurrentCulture.LCID = {CultureInfo.CurrentCulture.LCID}");
Console.WriteLine($"GetACP()    = {GetACP()}");
Console.WriteLine($"GetOEMCP()  = {GetOEMCP()}");
Console.WriteLine($"Encoding.Default.CodePage = {System.Text.Encoding.Default.CodePage}");
// Console.WriteLine("Press any key to continue...");
// Console.ReadKey();
