using System.Text;

// FirmaCatalogo: firma del catalogo dei modelli (spec Fase 2e §3). Uso e regole in Tool.cs.

// Gli accenti dei messaggi, anche in una console con la code page locale.
Console.OutputEncoding = Encoding.UTF8;
return FirmaCatalogo.Tool.Run(args);
