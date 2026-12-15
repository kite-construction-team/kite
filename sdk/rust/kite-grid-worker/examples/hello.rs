use kite_grid_worker::{json, Request, Response};

fn main() {
    kite_grid_worker::run(|req: Request| {
        let name = req.query_param("name").unwrap_or_else(|| "world".to_string());
        Response::json(
            200,
            json::object([
                ("greeting", json::str(format!("Hello, {name}!"))),
                ("method", json::str(req.method())),
                ("path", json::str(req.path())),
                ("bodyBytes", json::int(req.body_bytes().len() as i64)),
            ]),
        )
        .header("X-Worker", "rust-sdk")
    });
}
