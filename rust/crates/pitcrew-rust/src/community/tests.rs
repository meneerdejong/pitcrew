use super::*;
use crate::profile_sync::test_server::TestServer;

pub(super) fn signed() -> (TestServer, Api) {
    let server = TestServer::start();
    let api = Arc::new(PitCrewApiClient::new());
    api.set_base_url(&server.url());
    server.push(
        200,
        r#"{"user_id":42,"username":"A","token":"first-fixture"}"#,
    );
    assert!(api.login("A", "fixture", None).success);
    server.take();
    (server, api)
}

fn receive(page: &mut Community, api: &Api, tab: Tab, reply: Reply) {
    let (tx, rx) = mpsc::sync_channel(1);
    page.request = Some(rx);
    page.request_tab = tab;
    assert!(tx.send(Some(reply)).is_ok());
    page.poll(api);
}

fn chat(id: i32, peer: Option<i32>) -> Chat {
    Chat {
        id,
        peer,
        title: "Alex".into(),
        messages: Some(vec![]),
    }
}

#[test]
fn drafts_follow_the_user_or_team_and_survive_a_slow_acknowledgement() {
    let mut page = Community::default();
    let api = Arc::new(PitCrewApiClient::new());
    page.select_chat(chat(0, Some(11)));
    page.draft = "direct".into();
    page.select_chat(chat(11, None));
    assert!(page.draft.is_empty());
    page.draft = "team".into();
    page.select_chat(chat(71, Some(11)));
    assert_eq!(page.draft, "direct");
    page.select_chat(chat(71, Some(11)));
    assert_eq!(page.draft, "direct");
    page.tab = Tab::Voice;
    receive(
        &mut page,
        &api,
        Tab::Text,
        Reply::Sent {
            id: 71,
            text: "earlier".into(),
            sent: true,
        },
    );
    assert_eq!(page.draft, "direct");
    receive(
        &mut page,
        &api,
        Tab::Text,
        Reply::Sent {
            id: 71,
            text: "direct".into(),
            sent: true,
        },
    );
    assert!(page.draft.is_empty());
    assert_eq!(page.tab, Tab::Voice);
    page.select_chat(chat(11, None));
    assert_eq!(page.draft, "team");
}

#[test]
fn first_dm_is_created_only_on_send_then_retried_on_the_same_conversation() {
    let (server, api) = signed();
    let auth = api.capability_auth().unwrap();
    server.push(200, r#"{"conversations":[]}"#);
    let chat = Chat::direct(&api, 12, "Alex".into()).unwrap();
    assert_eq!(chat.id, 0);
    assert_eq!(
        api.send_chat_for_profile(&auth, 0, chat.peer, " "),
        (0, false)
    );
    let calls = server.take();
    assert_eq!(calls.len(), 1);
    assert_eq!(calls[0].method, "GET");
    server.push(200, r#"{"conversation_id":71}"#);
    server.push(503, "{}");
    let (id, sent) = api.send_chat_for_profile(&auth, 0, chat.peer, "Race");
    assert_eq!((id, sent), (71, false));
    server.push(201, "{}");
    assert_eq!(
        api.send_chat_for_profile(&auth, id, chat.peer, "Race"),
        (71, true)
    );
    let calls = server.take();
    assert_eq!(calls.len(), 3);
    assert_eq!(calls[0].target, "/api/conversations");
    assert_eq!(calls[0].text(), r#"{"user_id":12}"#);
    for call in &calls[1..] {
        assert_eq!(call.target, "/api/conversations/71/messages");
        assert_eq!(call.text(), r#"{"body":"Race"}"#);
        assert_eq!(call.header("Authorization"), Some("Bearer first-fixture"));
    }

    server.push(
        200,
        r#"{"user_id":43,"username":"B","token":"new-fixture"}"#,
    );
    assert!(api.login("B", "fixture", None).success);
    server.take();
    assert_eq!(
        api.send_chat_for_profile(&auth, id, chat.peer, "Race"),
        (71, false)
    );
    assert!(!api.mark_read_for_profile(&auth, id));
    assert!(!api.moderate_for_profile(&auth, 12, "blocked"));
    assert!(server.take().is_empty());
}

#[test]
fn list_failures_are_independent_and_only_expanded_teams_refresh_their_members() {
    let (server, api) = signed();
    let social = notifications::client_for(&api.capability_auth().unwrap());
    server.push(200, r#"{"conversations":[{"id":71,"other_user":{"id":12,"username":"Alex"},"unread_count":3}]}"#);
    server.push(200, r#"{"users":[]}"#);
    server.push(503, "{}");
    server.push(200, r#"{"incoming":[{"id":52}]}"#);
    server.push(200, r#"{"teams":[{"id":1},{"id":2},{"id":3}]}"#);
    server.push(
        200,
        r#"{"team":{"member_list":[{"user_id":4,"username":"John"}]}}"#,
    );
    server.push(
        200,
        r#"{"team":{"member_list":[{"user_id":5,"username":"Alex"}]}}"#,
    );
    let lists = Lists::read(&social, &api, &[1, 3, 7]);
    assert!(lists.friends.is_none());
    assert_eq!(lists.requests.as_ref().unwrap().incoming.len(), 1);
    assert_eq!(lists.conversations.as_ref().unwrap()[0].peer, Some(12));
    assert_eq!(lists.members.len(), 2);
    assert_eq!(lists.members[&1][0].name, "John");
    assert_eq!(lists.members[&3][0].name, "Alex");
    let calls = server.take();
    assert_eq!(calls.len(), 7);
    assert_eq!(calls[5].target, "/api/teams/1");
    assert_eq!(calls[6].target, "/api/teams/3");

    let mut page = Community::default();
    receive(&mut page, &api, Tab::Paddock, Reply::Lists(lists));
    let mut incoming = chat(71, Some(12));
    incoming.messages.as_mut().unwrap().push(Message {
        sender: "Alex".into(),
        body: "Hi".into(),
        when: String::new(),
        mine: false,
    });
    receive(&mut page, &api, Tab::Text, Reply::Chat(incoming));
    assert!(page.chat.is_none());
    assert_eq!(page.tab, Tab::Paddock);
    assert!(server.take().is_empty());
    let unread =
        |p: &Community| p.lists.as_ref().unwrap().conversations.as_ref().unwrap()[0].unread;
    receive(&mut page, &api, Tab::Text, Reply::Read(71, false));
    assert_eq!(unread(&page), 3);
    receive(&mut page, &api, Tab::Text, Reply::Read(71, true));
    assert_eq!(unread(&page), 0);
}
