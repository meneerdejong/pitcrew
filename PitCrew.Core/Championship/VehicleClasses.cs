using System.Collections.Generic;

namespace PitCrewSharp.Core.Championship
{
    /// <summary>
    /// Eén AMS2-voertuigklasse. FileName is de EXACTE naam die het custom AI XML-bestand
    /// moet krijgen (inclusief eventuele spaties, zonder extensie) — bijv. "Group C" wordt
    /// "Group C.xml" in UserData\CustomAIDrivers\.
    /// </summary>
    public record VehicleClass(string FileName, string DisplayName, string Category)
    {
        /// <summary>
        /// De klassenaam zoals een mens hem kent. Een record maakt hier anders
        /// zelf iets van - "VehicleClass { FileName = ARC_Cam, ... }" - en dat
        /// stond dan in de keuzelijst zodra die dichtklapte.
        /// </summary>
        public override string ToString() => DisplayName;
    }

    /// <summary>
    /// Volledige, officiële lijst van AMS2-voertuigklassen zoals gepubliceerd door Reiza Studios
    /// zelf op het forum ("Information for Customizing AI drivers in AMS2", laatst bijgewerkt
    /// 6 juli 2026). Let op de exacte spelling/spaties: die bepalen de verplichte bestandsnaam.
    /// </summary>
    public static class VehicleClasses
    {
        public static readonly IReadOnlyList<VehicleClass> All = new List<VehicleClass>
        {
            // Open Wheel / Formule
            new("F-3", "Formula 3", "Open Wheel"),
            new("F-Junior", "Formula Junior", "Open Wheel"),
            new("F-Inter", "Formula Inter", "Open Wheel"),
            new("F-Trainer", "Formula Trainer", "Open Wheel"),
            new("F-Trainer_A", "Formula Trainer A", "Open Wheel"),
            new("F-Vee", "Formula Vee", "Open Wheel"),
            new("F-Vee_Gen2", "Formula Vee Gen2", "Open Wheel"),
            new("F-Vintage_Gen1", "Formula Vintage Gen1", "Open Wheel"),
            new("F-Vintage_Gen2", "Formula Vintage Gen2", "Open Wheel"),
            new("F-Retro_Gen1", "Formula Retro Gen1", "Open Wheel"),
            new("F-Retro_Gen2", "Formula Retro Gen2", "Open Wheel"),
            new("F-Retro_Gen3", "Formula Retro Gen3", "Open Wheel"),
            new("F-Classic_Gen1", "Formula Classic Gen1", "Open Wheel"),
            new("F-Classic_Gen2", "Formula Classic Gen2", "Open Wheel"),
            new("F-Classic_Gen3", "Formula Classic Gen3", "Open Wheel"),
            new("F-Classic_Gen4", "Formula Classic Gen4", "Open Wheel"),
            new("F-Hitech_Gen1", "Formula HiTech Gen1", "Open Wheel"),
            new("F-Hitech_Gen2", "Formula HiTech Gen2", "Open Wheel"),
            new("F-V8_Gen1", "Formula V8 Gen1", "Open Wheel"),
            new("F-V8_Gen2", "Formula V8 Gen2", "Open Wheel"),
            new("F-V10_Gen1", "Formula V10 Gen1", "Open Wheel"),
            new("F-V10_Gen2", "Formula V10 Gen2", "Open Wheel"),
            new("F-V10_Gen3", "Formula V10 Gen3", "Open Wheel"),
            new("F-Ultimate", "Formula Ultimate", "Open Wheel"),
            new("F-Ultimate_Gen1", "Formula Ultimate Gen1", "Open Wheel"),
            new("F-Ultimate_Gen2", "Formula Ultimate Gen2", "Open Wheel"),
            new("F-Reiza", "Formula Reiza", "Open Wheel"),
            new("F-USA_Gen1", "Formula USA Gen1", "Open Wheel"),
            new("F-USA_Gen2", "Formula USA Gen2", "Open Wheel"),
            new("F-USA_Gen3", "Formula USA Gen3", "Open Wheel"),
            new("F-USA_2023", "Formula USA 2023", "Open Wheel"),
            new("F-Dirt", "Formula Dirt", "Open Wheel"),
            new("FE-G1", "Formula E Gen1", "Open Wheel"),

            // GT & Endurance
            new("GT1", "GT1", "GT & Endurance"),
            new("GT1_05", "GT1 (2005)", "GT & Endurance"),
            new("GT2_05", "GT2 (2005)", "GT & Endurance"),
            new("GT3", "GT3", "GT & Endurance"),
            new("GT3_Gen2", "GT3 Gen2", "GT & Endurance"),
            new("GT4", "GT4", "GT & Endurance"),
            new("GT5", "GT5", "GT & Endurance"),
            new("GTE", "GTE", "GT & Endurance"),
            new("GTOpen", "GT Open", "GT & Endurance"),
            new("GTR_04", "GTR (2004)", "GT & Endurance"),
            new("DPI", "DPi", "GT & Endurance"),
            new("LMDh", "LMDh", "GT & Endurance"),
            new("LMP1_05", "LMP1 (2005)", "GT & Endurance"),
            new("LMP2", "LMP2", "GT & Endurance"),
            new("LMP2_05", "LMP2 (2005)", "GT & Endurance"),
            new("LMP2_Gen1", "LMP2 Gen1", "GT & Endurance"),
            new("Group C", "Group C", "GT & Endurance"),
            new("LES_2025", "Le Mans Endurance Series 2025", "GT & Endurance"),

            // Prototypes
            new("P1", "Prototype P1", "Prototypes"),
            new("P1Gen2", "Prototype P1 Gen2", "Prototypes"),
            new("P2", "Prototype P2", "Prototypes"),
            new("P3", "Prototype P3", "Prototypes"),
            new("P4", "Prototype P4", "Prototypes"),

            // Stock cars, toerwagens & oval
            new("StockCar99", "Stock Car Brasil 1999", "Stock & Touring"),
            new("StockCarV8", "Stock Car V8", "Stock & Touring"),
            new("StockCarV8_2020", "Stock Car Pro Series 2020", "Stock & Touring"),
            new("StockCarV8_2021", "Stock Car Pro Series 2021", "Stock & Touring"),
            new("StockCarV8_2022", "Stock Car Pro Series 2022", "Stock & Touring"),
            new("StockCarV8_2023", "Stock Car Pro Series 2023", "Stock & Touring"),
            new("StockCarV8_2024", "Stock Car Pro Series 2024", "Stock & Touring"),
            new("Stock_USA_Gen1", "Stock USA Gen1", "Stock & Touring"),
            new("Stock_USA_Gen2", "Stock USA Gen2", "Stock & Touring"),
            new("Stock_USA_Gen3", "Stock USA Gen3", "Stock & Touring"),
            new("Stock_USA_Gen3_LM", "Stock USA Gen3 (Le Mans)", "Stock & Touring"),
            new("Opala79", "Opala Stock Car 1979", "Stock & Touring"),
            new("Opala86", "Opala Stock Car 1986", "Stock & Touring"),
            new("OldStock", "Old Stock Race", "Stock & Touring"),
            new("Group A", "Group A", "Stock & Touring"),
            new("SuperV8", "Super V8", "Stock & Touring"),
            new("Montana", "Copa Montana", "Stock & Touring"),

            // Spec / one-make series
            new("Carrera Cup", "Porsche Carrera Cup", "Spec Racing"),
            new("SprintRace", "Sprint Race", "Spec Racing"),
            new("Super Trofeo", "Lamborghini Super Trofeo", "Spec Racing"),
            new("Trofeo_2005", "Trofeo (2005)", "Spec Racing"),
            new("Procar", "BMW M1 Procar", "Spec Racing"),
            new("CopaUno", "Copa Uno", "Spec Racing"),
            new("CopaClassicB", "Copa Classic B", "Spec Racing"),
            new("CopaClassicFL", "Copa Classic FL", "Spec Racing"),
            new("CopaFusca", "Copa Fusca", "Spec Racing"),
            new("Cat620R", "Caterham 620R", "Spec Racing"),
            new("Cat_Academy", "Caterham Academy", "Spec Racing"),
            new("Cat_Superlight", "Caterham Superlight", "Spec Racing"),
            new("Cat_Supersport", "Caterham Supersport", "Spec Racing"),
            new("ARC_Cam", "Aussie Racing Camaro", "Spec Racing"),
            new("MiniChallenge", "Mini Challenge", "Spec Racing"),
            new("G40Cup", "Ginetta G40 Cup", "Spec Racing"),
            new("G55Supercup", "Ginetta G55 Supercup", "Spec Racing"),
            new("LancerCup", "Lancer Cup", "Spec Racing"),
            new("TSICup", "TSI Cup", "Spec Racing"),
            new("TC60S", "Touring Classics 60s", "Spec Racing"),
            new("TC60S2", "Touring Classics 60s (Tier 2)", "Spec Racing"),
            new("TC70S", "Touring Classics 70s", "Spec Racing"),
            new("ST96", "Silhouette Touring 1996", "Spec Racing"),
            new("STT", "Silhouette Touring", "Spec Racing"),

            // Wegauto's & supercars
            new("Hypercars", "Hypercars", "Road Cars"),
            new("Supercars", "Supercars", "Road Cars"),
            new("Street", "Street Cars", "Road Cars"),
            new("Hot Cars", "Hot Cars", "Road Cars"),

            // Karting, trucks & dirt/rallycross
            new("Kart125cc", "Kart 125cc", "Karting & Dirt"),
            new("KartGX390", "Kart GX390", "Karting & Dirt"),
            new("KartRental", "Kart Rental", "Karting & Dirt"),
            new("KartShifter", "Kart Shifter", "Karting & Dirt"),
            new("SuperKart", "Super Kart", "Karting & Dirt"),
            new("Kartcross", "Kartcross", "Karting & Dirt"),
            new("CopaTruck", "Copa Truck", "Karting & Dirt"),
            new("RX", "Rallycross", "Karting & Dirt"),
        };

        public static VehicleClass? FindByFileName(string fileName)
        {
            foreach (var c in All)
                if (string.Equals(c.FileName, fileName, System.StringComparison.OrdinalIgnoreCase))
                    return c;
            return null;
        }
    }
}
