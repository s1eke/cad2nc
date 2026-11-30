using System.Text;

try
{
    Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
}
catch (Exception error) when (error is IOException or PlatformNotSupportedException or UnauthorizedAccessException)
{
}

return await Cad2Nc.Application.CommandLine.RunAsync(args);
