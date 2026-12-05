using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

// Una riga per argomento ("ARG<tab>valore"), poi le righe dell'elenco ("LIST<tab>riga").
internal static class Program
{
    private static int Main(string[] args)
    {
        var lines = new List<string> { "CWD\t" + Environment.CurrentDirectory };
        for (var i = 0; i < args.Length; i++)
        {
            lines.Add("ARG\t" + args[i]);
            if (args[i] == "--input-files" && i + 1 < args.Length)
                foreach (var l in File.ReadAllLines(args[i + 1], new UTF8Encoding(false)))
                    lines.Add("LIST\t" + l);
        }
        var output = Environment.GetEnvironmentVariable("RB_FAKEAPP_OUT");
        if (string.IsNullOrEmpty(output)) return 2;
        File.WriteAllLines(output + ".tmp", lines, new UTF8Encoding(false));
        File.Move(output + ".tmp", output);
        return 0;
    }
}
