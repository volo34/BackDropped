namespace BackDropped.Core.Tests;

/// <summary>
/// Un catalogo con lo schema della spec Fase 2e §1 e i quattro modelli di oggi (testi approvati).
/// Le revisioni sono finte: i test non scaricano niente.
/// </summary>
internal static class TestCatalog
{
    public const string Rev1 = "1111111111111111111111111111111111111111";
    public const string Rev2 = "2222222222222222222222222222222222222222";
    public const string Rev3 = "3333333333333333333333333333333333333333";
    public const string Rev4 = "4444444444444444444444444444444444444444";

    public static string Json(string updated = "2026-12-01", string extraModels = "", int number = 1) => $$"""
        {
          "versione_schema": 1,
          "numero": {{number}},
          "aggiornato": "{{updated}}",
          "modelli": [
            {
              "chiave": "birefnet_hr_matting",
              "nome": "BiRefNet HR Matting",
              "descrizione": "Il più accurato. Circa 70 s per foto con il processore, 2 s con scheda video NVIDIA.",
              "caricatore": "transformers_seg",
              "repo": "ZhengPeng7/BiRefNet_HR-matting",
              "revisione": "{{Rev1}}",
              "risoluzione": 2048,
              "dimensione_mb": 420,
              "licenza": "MIT",
              "tempi": { "cpu_s": 70, "gpu_s": 2 },
              "nel_selettore": true
            },
            {
              "chiave": "birefnet_matting",
              "nome": "BiRefNet Matting",
              "descrizione": "Quasi accurato come BiRefNet HR Matting, più veloce. Circa 27 s per foto con il processore, meno di 1 s con scheda video NVIDIA.",
              "caricatore": "transformers_seg",
              "repo": "ZhengPeng7/BiRefNet-matting",
              "revisione": "{{Rev2}}",
              "risoluzione": 1024,
              "dimensione_mb": 420,
              "licenza": "MIT",
              "tempi": { "cpu_s": 27, "gpu_s": 1 },
              "nel_selettore": true
            },
            {
              "chiave": "birefnet_lite",
              "nome": "BiRefNet Lite",
              "descrizione": "Per anteprime e PC poco potenti. Circa 17 s per foto con il processore, 2 s con scheda video NVIDIA.",
              "caricatore": "transformers_seg",
              "repo": "ZhengPeng7/BiRefNet_lite",
              "revisione": "{{Rev3}}",
              "risoluzione": 1024,
              "dimensione_mb": 170,
              "licenza": "MIT",
              "tempi": { "cpu_s": 17, "gpu_s": 2 },
              "nel_selettore": true
            },
            {
              "chiave": "ben2",
              "nome": "Bordo nativo",
              "descrizione": "Bordi morbidi senza rifinitura.",
              "caricatore": "ben2",
              "repo": "PramaLLC/BEN2",
              "revisione": "{{Rev4}}",
              "risoluzione": 1024,
              "dimensione_mb": 380,
              "licenza": "MIT",
              "tempi": { "cpu_s": 30, "gpu_s": 1 },
              "nel_selettore": false
            }{{extraModels}}
          ]
        }
        """;

    public static readonly Catalog Default = Catalog.Parse(Json());
}
