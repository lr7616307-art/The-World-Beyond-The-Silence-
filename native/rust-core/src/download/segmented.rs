//! Parallel byte-range downloading for one large file.
//!
//! The remaining part of the file is split into a few contiguous segments that are fetched
//! at the same time and written at their own offsets in one pre-sized file. Nothing is
//! assumed about the server: [`probe`] must see a correct `206` + `Content-Range` first,
//! otherwise the caller keeps using the ordinary single stream.
//!
//! Safety rules that keep a resumed file correct:
//! - A segment only counts bytes that have really been written (`done`), never buffered ones.
//! - What can be resumed later is the *contiguous* prefix ([`Segmented::contiguous`]);
//!   bytes that sit behind a gap are simply fetched again.

use crate::error::{LibationError, Result};
use futures_util::StreamExt;
use std::collections::HashMap;
use std::io::SeekFrom;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::Arc;
use std::time::Duration;
use tokio::io::{AsyncSeekExt, AsyncWriteExt};
use tokio::task::JoinHandle;

/// Below this many remaining bytes a single connection is just as fast.
pub(crate) const MIN_SEGMENTED_BYTES: u64 = 24 * 1024 * 1024;
const HEADER_TIMEOUT: Duration = Duration::from_secs(45);
const STALL_TIMEOUT: Duration = Duration::from_secs(45);
const FLUSH_BYTES: usize = 512 * 1024;
const SEGMENT_ATTEMPTS: u32 = 4;

fn net(message: impl Into<String>) -> LibationError {
    LibationError::NetworkError { message: message.into(), is_transient: true }
}

/// How many connections to use for this much data. Deliberately small: more is not always faster.
pub(crate) fn segment_count(remaining: u64) -> usize {
    if remaining >= 256 * 1024 * 1024 { 4 } else if remaining >= 96 * 1024 * 1024 { 3 } else { 2 }
}

/// Splits `[start, total)` into `count` contiguous, non-overlapping inclusive ranges.
pub(crate) fn split_ranges(start: u64, total: u64, count: usize) -> Vec<(u64, u64)> {
    if total <= start || count == 0 { return Vec::new(); }
    let remaining = total - start;
    let size = (remaining + count as u64 - 1) / count as u64;
    let mut ranges = Vec::new();
    let mut from = start;
    while from < total {
        let to = (from + size).min(total) - 1;
        ranges.push((from, to));
        from = to + 1;
    }
    ranges
}

/// Parses `bytes <from>-<to>/<total>`.
pub(crate) fn parse_content_range(value: &str) -> Option<(u64, u64, u64)> {
    let rest = value.trim().strip_prefix("bytes ")?;
    let (range, total) = rest.split_once('/')?;
    let (from, to) = range.split_once('-')?;
    Some((from.trim().parse().ok()?, to.trim().parse().ok()?, total.trim().parse().ok()?))
}

fn range_request(
    client: &reqwest::Client,
    url: &str,
    headers: &HashMap<String, String>,
    from: u64,
    to: u64,
) -> reqwest::RequestBuilder {
    let mut request = client.get(url);
    for (key, value) in headers {
        request = request.header(key, value);
    }
    request.header("Range", format!("bytes={}-{}", from, to))
}

/// True only if the server answers a one-byte range request with a correct `206`.
pub(crate) async fn probe(
    client: &reqwest::Client,
    url: &str,
    headers: &HashMap<String, String>,
    start: u64,
    total: u64,
) -> bool {
    if start >= total { return false; }
    let sent = tokio::time::timeout(HEADER_TIMEOUT, range_request(client, url, headers, start, start).send()).await;
    let Ok(Ok(response)) = sent else { return false };
    if response.status() != reqwest::StatusCode::PARTIAL_CONTENT { return false; }
    let range = response
        .headers()
        .get(reqwest::header::CONTENT_RANGE)
        .and_then(|v| v.to_str().ok())
        .and_then(parse_content_range);
    matches!(range, Some((from, to, size)) if from == start && to == start && size == total)
}

async fn fetch_segment(
    client: &reqwest::Client,
    url: &str,
    headers: &HashMap<String, String>,
    path: &Path,
    seg_start: u64,
    seg_end: u64,
    done: &AtomicU64,
) -> Result<()> {
    let from = seg_start + done.load(Ordering::Acquire);
    if from > seg_end { return Ok(()); }
    let response = tokio::time::timeout(HEADER_TIMEOUT, range_request(client, url, headers, from, seg_end).send())
        .await
        .map_err(|_| net("The server took too long to answer."))?
        .map_err(|e| net(format!("Request failed: {}", e)))?;
    if response.status() != reqwest::StatusCode::PARTIAL_CONTENT {
        return Err(net(format!("Unexpected HTTP {} for a range request", response.status())));
    }
    let range = response
        .headers()
        .get(reqwest::header::CONTENT_RANGE)
        .and_then(|v| v.to_str().ok())
        .and_then(parse_content_range);
    if !matches!(range, Some((f, t, _)) if f == from && t == seg_end) {
        return Err(net("The server returned the wrong part of the file."));
    }

    let mut file = tokio::fs::OpenOptions::new().write(true).open(path).await?;
    file.seek(SeekFrom::Start(from)).await?;
    let mut stream = response.bytes_stream();
    let mut pending: Vec<u8> = Vec::with_capacity(FLUSH_BYTES + 64 * 1024);
    let mut outcome: Result<()> = Ok(());
    let limit = seg_end - seg_start + 1;
    loop {
        match tokio::time::timeout(STALL_TIMEOUT, stream.next()).await {
            Err(_) => { outcome = Err(net("The download stalled.")); break; }
            Ok(None) => break,
            Ok(Some(Err(e))) => { outcome = Err(net(format!("Stream error: {}", e))); break; }
            Ok(Some(Ok(chunk))) => {
                if done.load(Ordering::Acquire) + pending.len() as u64 + chunk.len() as u64 > limit {
                    outcome = Err(net("The server sent more data than requested."));
                    break;
                }
                pending.extend_from_slice(&chunk);
                if pending.len() >= FLUSH_BYTES {
                    if let Err(e) = file.write_all(&pending).await { pending.clear(); outcome = Err(e.into()); break; }
                    done.fetch_add(pending.len() as u64, Ordering::AcqRel);
                    pending.clear();
                }
            }
        }
    }
    // Whatever arrived is written before returning, so the next attempt continues exactly there.
    if !pending.is_empty() && file.write_all(&pending).await.is_ok() {
        done.fetch_add(pending.len() as u64, Ordering::AcqRel);
    }
    let _ = file.flush().await;
    outcome?;
    if done.load(Ordering::Acquire) != limit {
        return Err(net("The connection closed before the end of this part."));
    }
    Ok(())
}

async fn run_segment(
    client: reqwest::Client,
    url: String,
    headers: HashMap<String, String>,
    path: PathBuf,
    seg_start: u64,
    seg_end: u64,
    done: Arc<AtomicU64>,
) -> Result<()> {
    let mut attempt = 0u32;
    loop {
        match fetch_segment(&client, &url, &headers, &path, seg_start, seg_end, &done).await {
            Ok(()) => return Ok(()),
            Err(error) => {
                attempt += 1;
                if attempt >= SEGMENT_ATTEMPTS { return Err(error); }
                tokio::time::sleep(Duration::from_secs(1u64 << attempt)).await;
            }
        }
    }
}

/// A running set of segment downloads.
pub(crate) struct Segmented {
    start: u64,
    ranges: Vec<(u64, u64)>,
    done: Vec<Arc<AtomicU64>>,
    handles: Vec<Option<JoinHandle<Result<()>>>>,
}

impl Segmented {
    pub(crate) fn spawn(
        client: &reqwest::Client,
        url: &str,
        headers: &HashMap<String, String>,
        path: &Path,
        start: u64,
        total: u64,
    ) -> Self {
        let ranges = split_ranges(start, total, segment_count(total - start));
        let mut done = Vec::new();
        let mut handles = Vec::new();
        for &(from, to) in &ranges {
            let counter = Arc::new(AtomicU64::new(0));
            done.push(Arc::clone(&counter));
            handles.push(Some(tokio::spawn(run_segment(
                client.clone(),
                url.to_string(),
                headers.clone(),
                path.to_path_buf(),
                from,
                to,
                counter,
            ))));
        }
        Self { start, ranges, done, handles }
    }

    /// Everything written so far, wherever it is (for the progress display).
    pub(crate) fn written(&self) -> u64 {
        self.start + self.done.iter().map(|d| d.load(Ordering::Acquire)).sum::<u64>()
    }

    /// The part from the start of the file with no gaps: the only part a later resume may trust.
    pub(crate) fn contiguous(&self) -> u64 {
        let mut total = self.start;
        for (index, &(from, to)) in self.ranges.iter().enumerate() {
            let length = to - from + 1;
            let done = self.done[index].load(Ordering::Acquire).min(length);
            total += done;
            if done < length { break; }
        }
        total
    }

    /// Collects finished segments. `Ok(true)` once every segment has completed.
    pub(crate) async fn poll(&mut self) -> Result<bool> {
        for slot in self.handles.iter_mut() {
            if slot.as_ref().map_or(false, |h| h.is_finished()) {
                let handle = slot.take().expect("checked above");
                match handle.await {
                    Ok(Ok(())) => {}
                    Ok(Err(error)) => return Err(error),
                    Err(join) => return Err(net(format!("A download part stopped unexpectedly: {}", join))),
                }
            }
        }
        Ok(self.handles.iter().all(|h| h.is_none()))
    }

    pub(crate) fn abort(&mut self) {
        for slot in self.handles.iter_mut() {
            if let Some(handle) = slot.take() { handle.abort(); }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn ranges_cover_everything_exactly_once() {
        for (start, total, count) in [(0u64, 100u64, 4usize), (7, 100, 3), (0, 1, 2), (50, 51, 4), (0, 1_000_003, 4)] {
            let ranges = split_ranges(start, total, count);
            assert!(!ranges.is_empty());
            assert_eq!(ranges.first().unwrap().0, start);
            assert_eq!(ranges.last().unwrap().1, total - 1);
            for pair in ranges.windows(2) { assert_eq!(pair[0].1 + 1, pair[1].0); }
            let sum: u64 = ranges.iter().map(|(a, b)| b - a + 1).sum();
            assert_eq!(sum, total - start);
        }
    }

    #[test]
    fn nothing_to_split_gives_no_ranges() {
        assert!(split_ranges(10, 10, 3).is_empty());
        assert!(split_ranges(11, 10, 3).is_empty());
    }

    #[test]
    fn content_range_is_parsed_strictly() {
        assert_eq!(parse_content_range("bytes 0-0/1000"), Some((0, 0, 1000)));
        assert_eq!(parse_content_range("bytes 5-9/10"), Some((5, 9, 10)));
        assert_eq!(parse_content_range("bytes 5-9/*"), None);
        assert_eq!(parse_content_range("items 5-9/10"), None);
    }

    #[test]
    fn connection_count_stays_small() {
        assert_eq!(segment_count(30 * 1024 * 1024), 2);
        assert_eq!(segment_count(100 * 1024 * 1024), 3);
        assert_eq!(segment_count(900 * 1024 * 1024), 4);
    }
}
