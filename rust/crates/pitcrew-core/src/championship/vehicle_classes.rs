//! Port of `Championship/VehicleClasses.cs`.

use super::dotnet::eq_ignore_case;
use std::fmt;

/// One AMS2 vehicle class. `file_name` is the EXACT name the custom AI XML file must get (including any spaces,
/// without extension): "Group C" becomes "Group C.xml" in `UserData\CustomAIDrivers\`.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct VehicleClass {
    pub file_name: &'static str,
    pub display_name: &'static str,
    pub category: &'static str,
}

/// The class name as a person knows it (what a list shows).
impl fmt::Display for VehicleClass {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(self.display_name)
    }
}

const fn class(file_name: &'static str, display_name: &'static str, category: &'static str) -> VehicleClass {
    VehicleClass { file_name, display_name, category }
}

/// Complete, official list of AMS2 vehicle classes as published by Reiza Studios itself on the forum ("Information
/// for Customizing AI drivers in AMS2", last updated 6 July 2026). Mind the exact spelling and spaces: they decide the
/// file name that is required.
pub static ALL: [VehicleClass; 109] = [
    // Open Wheel / Formule
    class("F-3", "Formula 3", "Open Wheel"),
    class("F-Junior", "Formula Junior", "Open Wheel"),
    class("F-Inter", "Formula Inter", "Open Wheel"),
    class("F-Trainer", "Formula Trainer", "Open Wheel"),
    class("F-Trainer_A", "Formula Trainer A", "Open Wheel"),
    class("F-Vee", "Formula Vee", "Open Wheel"),
    class("F-Vee_Gen2", "Formula Vee Gen2", "Open Wheel"),
    class("F-Vintage_Gen1", "Formula Vintage Gen1", "Open Wheel"),
    class("F-Vintage_Gen2", "Formula Vintage Gen2", "Open Wheel"),
    class("F-Retro_Gen1", "Formula Retro Gen1", "Open Wheel"),
    class("F-Retro_Gen2", "Formula Retro Gen2", "Open Wheel"),
    class("F-Retro_Gen3", "Formula Retro Gen3", "Open Wheel"),
    class("F-Classic_Gen1", "Formula Classic Gen1", "Open Wheel"),
    class("F-Classic_Gen2", "Formula Classic Gen2", "Open Wheel"),
    class("F-Classic_Gen3", "Formula Classic Gen3", "Open Wheel"),
    class("F-Classic_Gen4", "Formula Classic Gen4", "Open Wheel"),
    class("F-Hitech_Gen1", "Formula HiTech Gen1", "Open Wheel"),
    class("F-Hitech_Gen2", "Formula HiTech Gen2", "Open Wheel"),
    class("F-V8_Gen1", "Formula V8 Gen1", "Open Wheel"),
    class("F-V8_Gen2", "Formula V8 Gen2", "Open Wheel"),
    class("F-V10_Gen1", "Formula V10 Gen1", "Open Wheel"),
    class("F-V10_Gen2", "Formula V10 Gen2", "Open Wheel"),
    class("F-V10_Gen3", "Formula V10 Gen3", "Open Wheel"),
    class("F-Ultimate", "Formula Ultimate", "Open Wheel"),
    class("F-Ultimate_Gen1", "Formula Ultimate Gen1", "Open Wheel"),
    class("F-Ultimate_Gen2", "Formula Ultimate Gen2", "Open Wheel"),
    class("F-Reiza", "Formula Reiza", "Open Wheel"),
    class("F-USA_Gen1", "Formula USA Gen1", "Open Wheel"),
    class("F-USA_Gen2", "Formula USA Gen2", "Open Wheel"),
    class("F-USA_Gen3", "Formula USA Gen3", "Open Wheel"),
    class("F-USA_2023", "Formula USA 2023", "Open Wheel"),
    class("F-Dirt", "Formula Dirt", "Open Wheel"),
    class("FE-G1", "Formula E Gen1", "Open Wheel"),

    // GT & Endurance
    class("GT1", "GT1", "GT & Endurance"),
    class("GT1_05", "GT1 (2005)", "GT & Endurance"),
    class("GT2_05", "GT2 (2005)", "GT & Endurance"),
    class("GT3", "GT3", "GT & Endurance"),
    class("GT3_Gen2", "GT3 Gen2", "GT & Endurance"),
    class("GT4", "GT4", "GT & Endurance"),
    class("GT5", "GT5", "GT & Endurance"),
    class("GTE", "GTE", "GT & Endurance"),
    class("GTOpen", "GT Open", "GT & Endurance"),
    class("GTR_04", "GTR (2004)", "GT & Endurance"),
    class("DPI", "DPi", "GT & Endurance"),
    class("LMDh", "LMDh", "GT & Endurance"),
    class("LMP1_05", "LMP1 (2005)", "GT & Endurance"),
    class("LMP2", "LMP2", "GT & Endurance"),
    class("LMP2_05", "LMP2 (2005)", "GT & Endurance"),
    class("LMP2_Gen1", "LMP2 Gen1", "GT & Endurance"),
    class("Group C", "Group C", "GT & Endurance"),
    class("LES_2025", "Le Mans Endurance Series 2025", "GT & Endurance"),

    // Prototypes
    class("P1", "Prototype P1", "Prototypes"),
    class("P1Gen2", "Prototype P1 Gen2", "Prototypes"),
    class("P2", "Prototype P2", "Prototypes"),
    class("P3", "Prototype P3", "Prototypes"),
    class("P4", "Prototype P4", "Prototypes"),

    // Stock cars, toerwagens & oval
    class("StockCar99", "Stock Car Brasil 1999", "Stock & Touring"),
    class("StockCarV8", "Stock Car V8", "Stock & Touring"),
    class("StockCarV8_2020", "Stock Car Pro Series 2020", "Stock & Touring"),
    class("StockCarV8_2021", "Stock Car Pro Series 2021", "Stock & Touring"),
    class("StockCarV8_2022", "Stock Car Pro Series 2022", "Stock & Touring"),
    class("StockCarV8_2023", "Stock Car Pro Series 2023", "Stock & Touring"),
    class("StockCarV8_2024", "Stock Car Pro Series 2024", "Stock & Touring"),
    class("Stock_USA_Gen1", "Stock USA Gen1", "Stock & Touring"),
    class("Stock_USA_Gen2", "Stock USA Gen2", "Stock & Touring"),
    class("Stock_USA_Gen3", "Stock USA Gen3", "Stock & Touring"),
    class("Stock_USA_Gen3_LM", "Stock USA Gen3 (Le Mans)", "Stock & Touring"),
    class("Opala79", "Opala Stock Car 1979", "Stock & Touring"),
    class("Opala86", "Opala Stock Car 1986", "Stock & Touring"),
    class("OldStock", "Old Stock Race", "Stock & Touring"),
    class("Group A", "Group A", "Stock & Touring"),
    class("SuperV8", "Super V8", "Stock & Touring"),
    class("Montana", "Copa Montana", "Stock & Touring"),

    // Spec / one-make series
    class("Carrera Cup", "Porsche Carrera Cup", "Spec Racing"),
    class("SprintRace", "Sprint Race", "Spec Racing"),
    class("Super Trofeo", "Lamborghini Super Trofeo", "Spec Racing"),
    class("Trofeo_2005", "Trofeo (2005)", "Spec Racing"),
    class("Procar", "BMW M1 Procar", "Spec Racing"),
    class("CopaUno", "Copa Uno", "Spec Racing"),
    class("CopaClassicB", "Copa Classic B", "Spec Racing"),
    class("CopaClassicFL", "Copa Classic FL", "Spec Racing"),
    class("CopaFusca", "Copa Fusca", "Spec Racing"),
    class("Cat620R", "Caterham 620R", "Spec Racing"),
    class("Cat_Academy", "Caterham Academy", "Spec Racing"),
    class("Cat_Superlight", "Caterham Superlight", "Spec Racing"),
    class("Cat_Supersport", "Caterham Supersport", "Spec Racing"),
    class("ARC_Cam", "Aussie Racing Camaro", "Spec Racing"),
    class("MiniChallenge", "Mini Challenge", "Spec Racing"),
    class("G40Cup", "Ginetta G40 Cup", "Spec Racing"),
    class("G55Supercup", "Ginetta G55 Supercup", "Spec Racing"),
    class("LancerCup", "Lancer Cup", "Spec Racing"),
    class("TSICup", "TSI Cup", "Spec Racing"),
    class("TC60S", "Touring Classics 60s", "Spec Racing"),
    class("TC60S2", "Touring Classics 60s (Tier 2)", "Spec Racing"),
    class("TC70S", "Touring Classics 70s", "Spec Racing"),
    class("ST96", "Silhouette Touring 1996", "Spec Racing"),
    class("STT", "Silhouette Touring", "Spec Racing"),

    // Wegauto's & supercars
    class("Hypercars", "Hypercars", "Road Cars"),
    class("Supercars", "Supercars", "Road Cars"),
    class("Street", "Street Cars", "Road Cars"),
    class("Hot Cars", "Hot Cars", "Road Cars"),

    // Karting, trucks & dirt/rallycross
    class("Kart125cc", "Kart 125cc", "Karting & Dirt"),
    class("KartGX390", "Kart GX390", "Karting & Dirt"),
    class("KartRental", "Kart Rental", "Karting & Dirt"),
    class("KartShifter", "Kart Shifter", "Karting & Dirt"),
    class("SuperKart", "Super Kart", "Karting & Dirt"),
    class("Kartcross", "Kartcross", "Karting & Dirt"),
    class("CopaTruck", "Copa Truck", "Karting & Dirt"),
    class("RX", "Rallycross", "Karting & Dirt"),
];

pub fn find_by_file_name(file_name: &str) -> Option<&'static VehicleClass> {
    ALL.iter().find(|c| eq_ignore_case(c.file_name, file_name))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn classes_are_found_by_file_name_whatever_the_case() {
        assert_eq!((ALL[0].file_name, ALL[108].file_name), ("F-3", "RX"));
        let group_c = find_by_file_name("group c").unwrap();
        assert_eq!((group_c.file_name, group_c.display_name, group_c.category), ("Group C", "Group C", "GT & Endurance"));
        assert_eq!(find_by_file_name("F-Vee_Gen2").unwrap().to_string(), "Formula Vee Gen2");
        assert!(find_by_file_name("Formula Vee").is_none());
        // A file name is what tells classes apart
        let mut names: Vec<String> = ALL.iter().map(|c| c.file_name.to_uppercase()).collect();
        names.sort();
        names.dedup();
        assert_eq!(names.len(), ALL.len());
    }
}
