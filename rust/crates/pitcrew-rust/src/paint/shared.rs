//! Only a public gallery entry with a published mesh can be shown in this viewer.
//! PaintBooth's own shared-car mode keeps game export restricted to locally owned cars.
use std::io;
pub(crate) struct SharedLivery {
    pub id: i32,
    pub details: Vec<u8>,
    pub mesh_route: String,
    pub project: tempfile::NamedTempFile,
    pub mesh: tempfile::NamedTempFile,
}
pub(crate) fn view(livery: SharedLivery, user: Option<i32>) -> io::Result<String> {
    let data = crate::resources::data_root().map_err(io::Error::other)?;
    let root = crate::desktop::profile_root(&data, user).join("PaintBooth/Showroom");
    Ok(super::server::Painter::shared(livery, &pitcrew_services::phrases::L::lang(), &root)?.url())
}
