use super::*;
use crate::{community::Community, profile_sync::test_server::TestServer};

fn card(id: i32, public: bool) -> Card {
    Card {
        id,
        game: "ac".into(),
        car_id: "car_12".into(),
        title: format!("Design {id}"),
        has_mesh: true,
        is_public: public,
        username: None,
        car_name: None,
    }
}

fn frame(gallery: &mut Gallery, api: &Arc<PitCrewApiClient>) -> egui::FullOutput {
    let ctx = egui::Context::default();
    let bounds = egui::Rect::from_min_size(egui::Pos2::ZERO, egui::vec2(530., 360.));
    ctx.run(
        egui::RawInput {
            screen_rect: Some(bounds),
            ..Default::default()
        },
        |ctx| {
            egui::CentralPanel::default().show(ctx, |ui| gallery.ui(ui, api));
        },
    )
}

#[test]
fn an_embedded_open_delivers_the_project_once_without_launching_a_browser() {
    crate::resources::initialize_tool_language("en");
    let (server, api) = super::super::tests::signed();
    let mut community = Community::default();
    let g = &mut community.gallery;
    assert!(g.bind(&api));
    g.loaded = true;
    server.push(200, r#"{"livery":{"id":8,"game":"ac","title":"Silver","car_id":"car_12","is_public":true,"has_mesh":true}}"#);
    server.push(200, "paint");
    server.push(200, "mesh");
    let (tx, rx) = mpsc::sync_channel(2);
    let client = GalleryClient::new(&server.url(), api.auth_token()).unwrap();
    work(
        client,
        Action::View(card(8, true), Destination::PaintBooth),
        &tx,
        1,
        "",
        false,
    )
    .unwrap();
    drop(tx);
    g.pending = Some(rx);
    let output = frame(g, &api);
    assert!(!output
        .platform_output
        .commands
        .iter()
        .any(|c| matches!(c, egui::OutputCommand::OpenUrl(_))));
    let item = community.take_paint_livery().unwrap();
    assert_eq!(item.id, 8);
    assert_eq!(std::fs::read(item.project.path()).unwrap(), b"paint");
    assert_eq!(std::fs::read(item.mesh.path()).unwrap(), b"mesh");
    assert!(community.take_paint_livery().is_none());
    let requests = server.take();
    assert_eq!(requests.len(), 3);
    assert!(requests.iter().all(|r| r.header("Authorization").is_none()));
}

#[test]
fn private_or_unpublished_models_cannot_be_opened_in_either_viewer() {
    let server = TestServer::start();
    let (tx, rx) = mpsc::sync_channel(1);
    let mut without_mesh = card(2, true);
    without_mesh.has_mesh = false;
    for c in [card(1, false), without_mesh, card(0, true)] {
        assert!(!c.viewable());
        for where_to in [Destination::PaintBooth, Destination::Browser] {
            let client = GalleryClient::new(&server.url(), Some("owner".into())).unwrap();
            assert!(work(client, Action::View(c.clone(), where_to), &tx, 1, "", true).is_none());
        }
    }
    assert!(rx.try_recv().is_err());
    assert!(server.take().is_empty());
}

#[test]
fn a_new_profile_or_endpoint_drops_queued_operations_and_thumbnail_results() {
    let (server, api) = super::super::tests::signed();
    let mut gallery = Gallery::default();
    assert!(gallery.bind(&api));
    gallery.mine = true;
    gallery.confirm = Some(7);
    gallery.queued = Some(Action::Delete(7));
    let (tx, rx) = mpsc::sync_channel(2);
    gallery.pending = Some(rx);
    api.logout();
    assert!(!gallery.bind(&api));
    assert!(!gallery.mine && gallery.confirm.is_none() && gallery.queued.is_none());
    assert!(tx.send(Event::Deleted(7)).is_err());
    gallery.number = 3;
    api.set_base_url(&format!("{}/other", server.url()));
    assert!(!gallery.bind(&api));
    assert_eq!(gallery.number, 1);
    assert!(server.take().is_empty());
}

#[test]
fn pager_stays_visible_below_a_scrollable_page_and_recovers_after_deletion() {
    crate::resources::initialize_tool_language("en");
    let server = TestServer::start();
    let api = Arc::new(PitCrewApiClient::new());
    api.set_base_url(&server.url());
    let mut g = Gallery::default();
    g.bind(&api);
    g.loaded = true;
    g.total = 25;
    g.more = true;
    g.tiles = (1..=24)
        .map(|id| Tile {
            card: card(id, true),
            texture: None,
            failed: true,
        })
        .collect();
    let output = frame(&mut g, &api);
    let label = L::get_args("ui.gallery.page", &["1".into(), "2".into()]);
    assert!(output
        .shapes
        .iter()
        .any(|shape| matches!(&shape.shape, egui::Shape::Text(t)
        if t.galley.job.text==label && t.pos.y < 350. && shape.clip_rect.contains(t.pos))));
    let (tx, rx) = mpsc::sync_channel(1);
    let page = Page {
        liveries: vec![],
        total: 24,
        has_more: false,
    };
    tx.send(Event::Page(
        page,
        GalleryClient::new(&server.url(), None).unwrap(),
    ))
    .ok()
    .unwrap();
    g.pending = Some(rx);
    g.number = 2;
    server.push(200, r#"{"liveries":[],"total":24,"has_more":false}"#);
    frame(&mut g, &api);
    assert_eq!(g.number, 1);
    if let Some(worker) = g.worker.take() {
        worker.join().unwrap();
        assert_eq!(server.take()[0].target, "/api/liveries?page=1&limit=24");
    }
}

// One gzip-compressed RGBA pixel in the same project format as the web editor.
const EDITABLE: &str = r#"{"v":1,"paint":{"v":2,"w":1,"h":1,"mask":"H4sIAAAAAAAC//vPwfEfANDtiRQEAAAA","layers":[{"id":1,"name":"Red","data":"H4sIAAAAAAAC//vPwfEfANDtiRQEAAAA"}]}}"#;

#[test]
fn apply_uses_only_the_matching_local_car_and_the_selected_owners_credentials() {
    crate::resources::initialize_tool_language("en");
    let (server, api) = super::super::tests::signed();
    for public in [true, false] {
        let mut community = Community::default();
        assert!(community.gallery.bind(&api));
        community.gallery.mine = !public;
        community.gallery.loaded = true;
        community.set_paint_car(Some(("ac", "car_12")));
        let mut c = card(8, public);
        c.has_mesh = false;
        assert!(c.can_apply(community.gallery.paint_car.as_ref(), !public));
        assert!(!c.can_apply(None, true));
        assert!(!c.can_apply(Some(&("ams2".into(), "car_12".into())), true));
        assert!(!c.can_apply(Some(&("ac".into(), "other".into())), true));
        if !public {
            assert!(!c.can_apply(community.gallery.paint_car.as_ref(), false));
            let anonymous = GalleryClient::new(&server.url(), None).unwrap();
            assert!(anonymous.paint_project(&c, true).is_none());
            let owner = GalleryClient::new(&server.url(), api.auth_token()).unwrap();
            assert!(owner.paint_project(&c, false).is_none());
            assert!(server.take().is_empty());
        }
        let details = serde_json::json!({"success":true,"livery":{"id":8,"game":"ac","title":"Silver","car_id":"car_12","is_public":public,"has_mesh":false}});
        server.push(200, &details.to_string());
        server.push(200, EDITABLE);
        let (tx, rx) = mpsc::sync_channel(2);
        let client = GalleryClient::new(&server.url(), api.auth_token()).unwrap();
        work(client, Action::Apply(c), &tx, 1, "", !public).unwrap();
        drop(tx);
        community.gallery.pending = Some(rx);
        let output = frame(&mut community.gallery, &api);
        assert!(output
            .platform_output
            .commands
            .iter()
            .all(|c| !matches!(c, egui::OutputCommand::OpenUrl(_))));
        let item = community.take_paint_project().unwrap();
        assert_eq!(item.id, 8);
        assert_eq!(item.title, "Silver");
        assert_eq!(
            std::fs::read_to_string(item.project.path()).unwrap(),
            EDITABLE
        );
        assert!(community.take_paint_project().is_none());
        let requests = server.take();
        assert_eq!(requests.len(), 2);
        assert!(requests
            .iter()
            .all(|r| r.header("Authorization") == (!public).then_some("Bearer first-fixture")));
        let (tx, rx) = mpsc::sync_channel(1);
        tx.send(Event::Project(item)).unwrap();
        community.gallery.pending = Some(rx);
        community.set_paint_car(Some(("ac", "changed")));
        frame(&mut community.gallery, &api);
        assert!(community.take_paint_project().is_none());
        assert_eq!(community.gallery.status, Some("ui.gallery.error"));
    }
}

#[test]
fn apply_rechecks_visibility_car_and_compressed_paint_before_replacing_layers() {
    let server = TestServer::start();
    let client = GalleryClient::new(&server.url(), None).unwrap();
    let c = card(8, true);
    let valid = r#"{"success":true,"livery":{"id":8,"game":"ac","title":"Silver","car_id":"car_12","is_public":true}}"#;
    for invalid in [
        valid.replace("car_12", "other"),
        valid.replace("true}}", "false}}"),
        valid.replace("\"id\":8", "\"id\":9"),
    ] {
        server.push(200, &invalid);
        assert!(client.paint_project(&c, false).is_none());
        assert_eq!(server.take().len(), 1);
    }
    for bad in [
        EDITABLE.replace("\"w\":1", "\"w\":2"),
        EDITABLE.replace("ANDti", "BADti"),
        EDITABLE.replace("\"v\":2", "\"v\":3"),
    ] {
        server.push(200, valid);
        server.push(200, &bad);
        assert!(client.paint_project(&c, false).is_none());
        assert_eq!(server.take().len(), 2);
    }
}
