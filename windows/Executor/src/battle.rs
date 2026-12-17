//! Battle.net detached direct messages. No launch, contact search or chat history.
mod editor;
mod identity;
mod publisher;

use crate::{Failure, Target, activate, input, launch, now, teams};
use editor::{Editor, PLACEHOLDER};
use serde::Deserialize;
use sha2::{Digest, Sha256};
use std::{thread, time::Duration};

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Message {
    window: isize,
    pid: u32,
    recipient: String,
    body: String,
}

impl Message {
    fn target(&self, expires: u64) -> Result<Target, Failure> {
        if self.window == 0
            || self.pid == 0
            || !teams::person(&self.recipient)
            || self.body.is_empty()
            || self.body == PLACEHOLDER
            || !teams::plain_body(&self.body)
        {
            return Err(Failure::Denied);
        }
        Ok(Target {
            window: self.window,
            pid: self.pid,
            expires,
        })
    }

    fn proof(&self) -> [u8; 32] {
        let mut hash = Sha256::new();
        hash.update(self.window.to_le_bytes());
        hash.update(self.pid.to_le_bytes());
        for value in [&self.recipient, &self.body] {
            hash.update(value.len().to_le_bytes());
            hash.update(value);
        }
        hash.finalize().into()
    }
}

pub(crate) struct Receipt {
    proof: [u8; 32],
    identity: editor::Identity,
    expires: u64,
}

impl Receipt {
    fn matches(&self, proof: [u8; 32], identity: editor::Identity, at: u64) -> bool {
        self.proof == proof && self.identity == identity && at < self.expires
    }
}

fn pin(target: &Target, path: &str) -> Result<launch::PinnedApplication, Failure> {
    if !path
        .rsplit('\\')
        .next()
        .is_some_and(|name| name.eq_ignore_ascii_case("Battle.net.exe"))
    {
        return Err(Failure::Denied);
    }
    publisher::verify(path, target.expires)
}

pub(crate) fn preflight(
    target: &Target,
    path: &str,
    recipient: &str,
) -> Result<launch::PinnedApplication, Failure> {
    if !teams::person(recipient) {
        return Err(Failure::Denied);
    }
    let image = pin(target, path)?;
    if !Editor::read(target, recipient)?.contains(PLACEHOLDER)? {
        return Err(Failure::DraftExists);
    }
    crate::check_deadline(target.expires)?;
    Ok(image)
}

pub(crate) fn check(message: Message, expires: u64) -> Result<(), Failure> {
    let target = message.target(expires)?;
    let process = activate::process(target.pid)?;
    preflight(&target, &activate::image(*process)?, &message.recipient).map(drop)
}

fn run(message: Message, expires: u64, receipt: Option<Receipt>) -> Result<Receipt, Failure> {
    let target = message.target(expires)?;
    target.check()?;
    let process = activate::process(target.pid)?;
    let _image = pin(&target, &activate::image(*process)?)?;
    let editor = Editor::read(&target, &message.recipient)?;
    let current = || {
        target.check()?;
        let observed = Editor::read(&target, &message.recipient)?;
        if observed.identity != editor.identity {
            return Err(Failure::Changed);
        }
        Ok(observed)
    };
    let proof = message.proof();
    let expected = if let Some(receipt) = receipt {
        if !receipt.matches(proof, editor.identity, now()) {
            return Err(Failure::Changed);
        }
        if !editor.contains(&message.body)? {
            return Err(Failure::Changed);
        }
        editor.focused(&target, &message.recipient)?;
        if now() >= receipt.expires {
            return Err(Failure::Changed);
        }
        input::submit_battle_draft(&target)?;
        PLACEHOLDER
    } else {
        if !editor.contains(PLACEHOLDER)? {
            return Err(Failure::DraftExists);
        }
        editor.take_focus(&target)?;
        let editor = current()?;
        if !editor.contains(PLACEHOLDER)? {
            return Err(Failure::DraftExists);
        }
        editor.focused(&target, &message.recipient)?;
        editor.write(&message.body)?;
        &message.body
    };

    // Repeat observations only, never a write or submit. An empty composer after
    // submission is a local acknowledgement, not proof of delivery.
    let deadline = now() + 1200;
    loop {
        let editor = current().map_err(|_| Failure::Compose)?;
        if editor.contains(expected).map_err(|_| Failure::Compose)? {
            target.check().map_err(|_| Failure::Compose)?;
            return Ok(Receipt {
                proof,
                identity: editor.identity,
                expires: now() + 90_000,
            });
        }
        if now() >= deadline {
            return Err(Failure::Compose);
        }
        thread::sleep(Duration::from_millis(40));
    }
}

pub(crate) fn draft(message: Message, expires: u64) -> Result<Receipt, Failure> {
    run(message, expires, None)
}

pub(crate) fn send(message: Message, expires: u64, receipt: Receipt) -> Result<(), Failure> {
    run(message, expires, Some(receipt)).map(drop)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn message(recipient: &str, body: &str) -> Message {
        Message {
            window: 1,
            pid: 2,
            recipient: recipient.into(),
            body: body.into(),
        }
    }

    #[test]
    fn only_direct_full_names_and_plain_single_line_messages() {
        let person = "Åse Nilsen";
        assert!(
            message(person, "Har du noen planer for jul?")
                .target(1)
                .is_ok()
        );
        for recipient in ["", "Åse", "Åse og Anders", "Åse, Anders", "@Åse Nilsen"] {
            assert!(message(recipient, "Hei").target(1).is_err());
        }
        for body in [
            "",
            " Hei",
            "Hei\n!",
            "Hei\r!",
            "/who",
            PLACEHOLDER,
            "He\u{202e}i",
            &"å".repeat(501),
        ] {
            assert!(message(person, body).target(1).is_err());
        }
    }

    #[test]
    fn receipt_requires_exact_body_person_window_and_process() {
        let proof = message("Åse Nilsen", "Hei").proof();
        assert_ne!(proof, message("Åse Nilsen", "Hei!").proof());
        assert_ne!(proof, message("Åse Olsen", "Hei").proof());
        let mut changed = message("Åse Nilsen", "Hei");
        changed.window += 1;
        assert_ne!(proof, changed.proof());
        changed.window -= 1;
        changed.pid += 1;
        assert_ne!(proof, changed.proof());
    }
}
