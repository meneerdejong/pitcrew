//! SHA-256 digests of prior PitCrew links in the official client history.
//! For each revision of PitCrew.Services/Integrations, concatenate each file
//! in AC or BNG order (links.rs) as install name, NUL, LF-normalized content,
//! NUL. The icon is always binary. Early BeamNG releases had one or two files.
//! Keep older entries when adding the previous version at a link update.

pub(super) const AC: &[&str] = &[
    "f4ed0307ec6bb18c4fcd9d5c4043e16729f0262b40ce050c3343dbc6f6a71713", // 4b073b6
    "1b680b889589cebdd242593a288df105200c08297605919623cf96f789d3bc1c", // ed9db24
    "b649820a4ee11158cbaf54d1f33ce8c9e191bb0e0ad2abe16a67d2de8df1b05b", // efbd9d8
    "582043ecc430ad19cc69f05ae145aa8e82b3143d7d8ea83572e9be944fe64153", // 0a70bdb
];
pub(super) const BEAM: &[&str] = &[
    "ed0355dcc0a00d0c75c00aade9e5ba91907b9f83b880f44476e863aefbbb0e32", // ed9db24
    "6090f0f54d838489da30ab6fa519a189bbcce29986be7048d16aa90b2813654c", // 68a09c5
    "f7fda56745986be3bb84d379007e657366636b5c3f4237a0cccc27ab16af0362", // 57a05ec
    "add82be86f065e200483d61c6ef06f2a7fb5642534be96563bf351c85a65c35f", // 111f460
    "3e3bf529c4c929b007a3021214a6c502c347a7ce8e9a2ae68e75ddeb33c91fd4", // c128452
    "d85cbe52ec10d2baa9191a91e19c986a8d5012aa995aba91e49d57b54d5e3e6d", // 40ad5b1
    "e8491dad1f242d3a8d4942aee7f3fe310aa2832dd3cba419bbe8df714794df06", // fdde4b7
    "d6ed295b88b82d9de67d2a5c75889a98254fe8febb579ffaddc53893d6fd94e4", // 681a328
    "fb413d63cbc0c1a1f80ea31e7dc0db6ce57823a03e9dbe4cc977a69f42b178fb", // ec2347b
    "7f0737ab64822a835711738d81bd755af642806277a8899a51d246a2092b9b2a", // 0d305a7
    "f79c17c3df913d928f1d920df9483ca47508d02ea863aa0052aede68e320529f", // ef29f1b
    "a65eed4311e6e4e6717ec3ff36be6de2ab1418c1aaf22739c670e2ce4328b6dd", // 3864fcb
    "52cd81d0494a6e7f25e2440ec3fbd4dd13f6fe1144308c281808945f00b1e74c", // dbf2047
    "d098907cc9db775281bd0a05dbac18a08e24cab24c39acabcb1bb915086bb831", // 5b2a7bd
    "c77400cf1173d5acacdf79994759c68ec9ef64087f0a409bccc340fa969086d9", // 15b144c
    "48a02064f8aae2c76388457b8fcbc08f5bb3f330c280cb1054e8f5cd40049087", // bf397df
    "2cf0c3e01bd43f29b15f288158b76b0dff67d17cdbc9b2ad50297ed8b94141a2", // 3055691
    "66ebdeb1d6d35a2130a401161e8b3c234632af0bcf52bbc72f1872c088e1ce51", // 8a31fce
    "f6ca2a92d6d83dae9b0f1efc5515b055f3dab06dbd5b00171ef22ea87add2299", // 3c6b922
    "e20cd1e9e8707adf7bcf08c4eae872eee0a50b306d1d2aad4173d83c00d3d0bf", // 9c4df63
    "01efe104678707ec1357c04106ffd88370b39501d78a6e9c93b041b6cdaeb576", // d41efc0
    "c7828e9e52409cb6a934599e94f8be1a474ca20bf747829cc76c70aa806960c1", // fed5780
    "7b9e0a5e7d9bf6a48aec20688f2d7bff4d975c1b3be3fb54bf0b910b91553b17", // af46628
];
