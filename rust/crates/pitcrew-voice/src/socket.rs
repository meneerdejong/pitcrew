//! Engine.IO v4 text packets on the default Socket.IO namespace. Voice signaling needs
//! events only. Both upgrade-capable proxies and HTTP-only proxies use the same event path.
use futures_util::{stream::SplitSink, SinkExt, StreamExt};
use reqwest::{redirect::Policy, Client, Response};
use serde_json::{json, Value};
use std::time::Duration;
use tokio::{net::TcpStream, sync::mpsc, task::JoinHandle};
use tokio_tungstenite::{
    connect_async_with_config,
    tungstenite::{protocol::WebSocketConfig, Message},
    MaybeTlsStream, WebSocketStream,
};
use url::Url;

const LIMIT: usize = 256 * 1024;
type Ws = WebSocketStream<MaybeTlsStream<TcpStream>>;
enum Writer {
    WebSocket(SplitSink<Ws, Message>),
    Polling(Client, Url),
}

pub(crate) struct Socket {
    writer: Writer,
    pub incoming: mpsc::Receiver<String>,
    reader: JoinHandle<()>,
}

impl Drop for Socket {
    fn drop(&mut self) {
        self.reader.abort();
    }
}

pub(crate) fn endpoint(base: &str) -> Result<Url, ()> {
    let mut url = Url::parse(base).map_err(|_| ())?;
    let secure = url.scheme() == "https";
    let fixture = cfg!(test) && url.scheme() == "http" && url.host_str() == Some("127.0.0.1");
    if !(secure || fixture)
        || !url.username().is_empty()
        || url.password().is_some()
        || url.host().is_none()
    {
        return Err(());
    }
    url.set_path("/socket.io/");
    url.set_fragment(None);
    url.set_query(None);
    Ok(url)
}

fn address(base: &Url, token: Option<&str>, mode: &str) -> Url {
    let mut url = base.clone();
    url.query_pairs_mut()
        .append_pair("EIO", "4")
        .append_pair("transport", mode);
    if let Some(token) = token {
        url.query_pairs_mut().append_pair("token", token);
    }
    url
}

fn opened(packet: &str) -> Result<String, ()> {
    let json: Value = serde_json::from_str(packet.strip_prefix('0').ok_or(())?).map_err(|_| ())?;
    json["sid"]
        .as_str()
        .filter(|s| !s.is_empty() && s.len() <= 256)
        .map(str::to_owned)
        .ok_or(())
}

async fn body(mut response: Response) -> Result<String, ()> {
    if !response.status().is_success() {
        return Err(());
    }
    let mut body = Vec::new();
    while let Some(bytes) = response.chunk().await.map_err(|_| ())? {
        if body.len() + bytes.len() > LIMIT {
            return Err(());
        }
        body.extend_from_slice(&bytes);
    }
    String::from_utf8(body).map_err(|_| ())
}

impl Socket {
    pub async fn connect(base: &Url, token: &str) -> Result<Self, ()> {
        if let Ok(Ok(socket)) =
            tokio::time::timeout(Duration::from_secs(8), Self::websocket(base, token)).await
        {
            return Ok(socket);
        }
        tokio::time::timeout(Duration::from_secs(10), Self::polling(base, token))
            .await
            .map_err(|_| ())?
    }

    async fn websocket(base: &Url, token: &str) -> Result<Self, ()> {
        let mut url = address(base, Some(token), "websocket");
        url.set_scheme(if base.scheme() == "https" {
            "wss"
        } else {
            "ws"
        })
        .map_err(|_| ())?;
        let config = WebSocketConfig {
            max_message_size: Some(LIMIT),
            max_frame_size: Some(LIMIT),
            ..Default::default()
        };
        let (mut socket, _) = connect_async_with_config(url, Some(config), true)
            .await
            .map_err(|_| ())?;
        let Some(Ok(Message::Text(open))) = socket.next().await else {
            return Err(());
        };
        opened(&open)?;
        let (writer, mut reader) = socket.split();
        let (send, incoming) = mpsc::channel(128);
        let reader = tokio::spawn(async move {
            while let Some(Ok(msg)) = reader.next().await {
                match msg {
                    Message::Text(packet) => {
                        if send.send(packet).await.is_err() {
                            break;
                        }
                    }
                    Message::Close(_) => break,
                    _ => {}
                }
            }
        });
        Ok(Self {
            writer: Writer::WebSocket(writer),
            incoming,
            reader,
        })
    }

    async fn polling(base: &Url, token: &str) -> Result<Self, ()> {
        let client = Client::builder()
            .redirect(Policy::none())
            .timeout(Duration::from_secs(50))
            .build()
            .map_err(|_| ())?;
        let first = client
            .get(address(base, Some(token), "polling"))
            .send()
            .await
            .map_err(|_| ())?;
        let sid = opened(&body(first).await?)?;
        let mut session = address(base, None, "polling");
        session.query_pairs_mut().append_pair("sid", &sid);
        let (send, incoming) = mpsc::channel(128);
        let (http, url) = (client.clone(), session.clone());
        let reader = tokio::spawn(async move {
            loop {
                let Ok(reply) = http.get(url.clone()).send().await else {
                    break;
                };
                let Ok(batch) = body(reply).await else { break };
                for packet in batch.split('\x1e') {
                    if send.send(packet.to_owned()).await.is_err() {
                        return;
                    }
                }
            }
        });
        Ok(Self {
            writer: Writer::Polling(client, session),
            incoming,
            reader,
        })
    }

    pub async fn send(&mut self, text: String) -> Result<(), ()> {
        let write = async {
            match &mut self.writer {
                Writer::WebSocket(s) => s.send(Message::Text(text)).await.map_err(|_| ()),
                Writer::Polling(http, url) => {
                    let response = http
                        .post(url.clone())
                        .header("Content-Type", "text/plain;charset=UTF-8")
                        .body(text)
                        .send()
                        .await
                        .map_err(|_| ())?;
                    if body(response).await? == "ok" {
                        Ok(())
                    } else {
                        Err(())
                    }
                }
            }
        };
        tokio::time::timeout(Duration::from_secs(5), write)
            .await
            .map_err(|_| ())?
    }

    pub async fn emit(&mut self, event: &str, data: Value) -> Result<(), ()> {
        self.send(format!("42{}", json!([event, data]))).await
    }
}
