//! 本地反向代理：唯一知道 API 令牌的进程内组件。
//!
//! 为什么需要它：Electron 用 `session.webRequest` 给回环请求注入 `X-Api-Token`。
//! Tauri 的 WebView 没有等价能力；而自定义 URI 协议会缓冲响应，问答的 SSE 流会失效。
//! 因此这里起一个只绑 `127.0.0.1` 的随机端口 HTTP 代理：
//! - 渲染进程只拿到 `http://127.0.0.1:<proxyPort>`，拿不到令牌；
//! - 代理转发请求时注入令牌，并原样流式转发响应体（SSE / 视频 Range 都可用）；
//! - 只接受 Tauri 页面来源，防止任意网页借本机代理读到知识库数据。

use std::sync::atomic::Ordering;
use std::sync::Arc;

use axum::body::Body;
use axum::extract::State;
use axum::http::{header, HeaderValue, Method, Request, Response, StatusCode};
use axum::response::IntoResponse;
use axum::{routing::any, Router};

use crate::state::{log, AppState, TOKEN_HEADER};

/// 启动代理并返回端口。绑定失败会让整个应用启动失败（没有代理界面必然全 401）。
pub fn start(state: Arc<AppState>) -> std::io::Result<u16> {
    let listener = std::net::TcpListener::bind(("127.0.0.1", 0))?;
    listener.set_nonblocking(true)?;
    let port = listener.local_addr()?.port();
    state
        .proxy_port
        .store(u32::from(port), Ordering::SeqCst);

    let router = Router::new().fallback(any(handle)).with_state(state);

    tauri::async_runtime::spawn(async move {
        match tokio::net::TcpListener::from_std(listener) {
            Ok(listener) => {
                log(&format!("local API proxy listening on 127.0.0.1:{port}"));
                if let Err(error) = axum::serve(listener, router).await {
                    log(&format!("local API proxy stopped: {error}"));
                }
            }
            Err(error) => log(&format!("local API proxy could not start: {error}")),
        }
    });

    Ok(port)
}

/// 只允许打包页面与本地 Vite 开发页使用代理。
fn origin_allowed(origin: &str) -> bool {
    matches!(
        origin,
        "tauri://localhost"
            | "http://tauri.localhost"
            | "https://tauri.localhost"
            | "http://localhost:5173"
            | "http://127.0.0.1:5173"
    )
}

fn add_cors(response: &mut Response<Body>, origin: Option<&str>) {
    let headers = response.headers_mut();
    if let Some(origin) = origin {
        if let Ok(value) = HeaderValue::from_str(origin) {
            headers.insert(header::ACCESS_CONTROL_ALLOW_ORIGIN, value);
        }
        headers.insert(header::VARY, HeaderValue::from_static("Origin"));
    }
    headers.insert(
        header::ACCESS_CONTROL_ALLOW_METHODS,
        HeaderValue::from_static("GET, POST, PUT, PATCH, DELETE, OPTIONS"),
    );
    headers.insert(
        header::ACCESS_CONTROL_ALLOW_HEADERS,
        HeaderValue::from_static(
            "Content-Type, Range, If-None-Match, X-Api-Token, Accept, Last-Event-ID",
        ),
    );
    headers.insert(
        header::ACCESS_CONTROL_EXPOSE_HEADERS,
        HeaderValue::from_static(
            "Content-Disposition, Content-Length, Content-Range, Accept-Ranges, ETag",
        ),
    );
}

/// 所有路径统一走这里。
async fn handle(State(state): State<Arc<AppState>>, request: Request<Body>) -> Response<Body> {
    let origin = request
        .headers()
        .get(header::ORIGIN)
        .and_then(|value| value.to_str().ok())
        .map(str::to_string);

    if let Some(value) = origin.as_deref() {
        if !origin_allowed(value) {
            log(&format!("proxy rejected origin {value}"));
            let mut response = StatusCode::FORBIDDEN.into_response();
            add_cors(&mut response, None);
            return response;
        }
    }

    if request.method() == Method::OPTIONS {
        let mut response = StatusCode::NO_CONTENT.into_response();
        add_cors(&mut response, origin.as_deref());
        return response;
    }

    let Some(backend) = state.backend_url() else {
        let mut response = (StatusCode::SERVICE_UNAVAILABLE, "backend not ready").into_response();
        add_cors(&mut response, origin.as_deref());
        return response;
    };

    let method = match reqwest::Method::from_bytes(request.method().as_str().as_bytes()) {
        Ok(method) => method,
        Err(_) => {
            let mut response = StatusCode::BAD_REQUEST.into_response();
            add_cors(&mut response, origin.as_deref());
            return response;
        }
    };

    let path = request
        .uri()
        .path_and_query()
        .map(|value| value.as_str())
        .unwrap_or("/");
    let target = format!("{backend}{path}");

    let mut headers = reqwest::header::HeaderMap::new();
    for (name, value) in request.headers() {
        if matches!(
            name.as_str(),
            "host" | "connection" | "transfer-encoding" | "content-length" | "accept-encoding"
        ) {
            continue;
        }
        headers.insert(name.clone(), value.clone());
    }
    if let Some(token) = state.token() {
        if let Ok(value) = HeaderValue::from_str(&token) {
            headers.insert(TOKEN_HEADER, value);
        }
    }

    let body = reqwest::Body::wrap_stream(request.into_body().into_data_stream());

    match state
        .http
        .request(method, &target)
        .headers(headers)
        .body(body)
        .send()
        .await
    {
        Ok(upstream) => {
            let status = StatusCode::from_u16(upstream.status().as_u16())
                .unwrap_or(StatusCode::BAD_GATEWAY);
            let mut builder = Response::builder().status(status);
            for (name, value) in upstream.headers() {
                if matches!(name.as_str(), "connection" | "transfer-encoding") {
                    continue;
                }
                builder = builder.header(name, value);
            }
            let mut response = builder
                .body(Body::from_stream(upstream.bytes_stream()))
                .unwrap_or_else(|_| StatusCode::BAD_GATEWAY.into_response());
            add_cors(&mut response, origin.as_deref());
            response
        }
        Err(error) => {
            log(&format!("proxy request failed: {error}"));
            let mut response = (
                StatusCode::BAD_GATEWAY,
                format!("backend request failed: {error}"),
            )
                .into_response();
            add_cors(&mut response, origin.as_deref());
            response
        }
    }
}
