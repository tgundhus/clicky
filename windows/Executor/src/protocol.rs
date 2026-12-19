use crate::{Failure, Target, button, catalog, check_deadline, favorite, input, launch, outlook};
use serde::Deserialize;
use std::io::{self, ErrorKind, Read, Write};

const MAX_FRAME: usize = 8192;

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Request {
    seq: u64,
    expires: u64,
    action: Action,
}

// One variant per operation. No syntax for command lines, arbitrary gestures or click coordinates.
#[derive(Deserialize)]
#[serde(rename_all = "snake_case", deny_unknown_fields)]
enum Action {
    Ping {},
    BattleCheck(crate::battle::Message),
    BattleDraft(crate::battle::Message),
    BattleSend(crate::battle::Message),
    TeamsSelect {
        window: isize,
        pid: u32,
        recipient: String,
        row: String,
        scope: String,
    },
    TeamsCheck {
        window: isize,
        pid: u32,
        recipient: String,
        editor: String,
        scope: String,
    },
    TeamsDraft(crate::teams::Message),
    TeamsSend(crate::teams::Message),
    Navigate {
        window: isize,
        pid: u32,
        operation: crate::navigation::Operation,
        label: String,
        runtime_id: String,
        bounds: [i32; 4],
    },
    Shortcut {
        window: isize,
        pid: u32,
        action: input::Shortcut,
    },
    Preview {
        window: isize,
        pid: u32,
        label: String,
        bounds: [i32; 4],
    },
    Click {
        window: isize,
        pid: u32,
        preview: u64,
    },
    Website {
        address: String,
    },
    Notepad {
        window: isize,
        pid: u32,
        text: String,
    },
    Calculate {
        window: isize,
        pid: u32,
        keys: String,
    },
    Minimize {
        window: isize,
        pid: u32,
    },
    Write {
        window: isize,
        pid: u32,
        label: String,
        text: String,
        #[serde(default)]
        append: bool,
    },
    OutlookRestore {
        window: isize,
        pid: u32,
    },
    OutlookCheck(outlook::view::Request),
    OutlookNavigate(outlook::view::Request),
    OutlookReturn {
        window: isize,
        pid: u32,
        restore: u64,
    },
    MattermostPrepare {
        window: isize,
        pid: u32,
        recipient: String,
        body: String,
        workspace: Option<String>,
    },
    MattermostPlace {
        window: isize,
        pid: u32,
        preview: u64,
        body: String,
        #[serde(default)]
        for_send: bool,
    },
    MattermostSend {
        window: isize,
        pid: u32,
        preview: u64,
        body: String,
    },
    Activate {
        window: isize,
        pid: u32,
        destination: isize,
        owner: u32,
        app: crate::activate::App,
    },
    Builtin {
        name: String,
    },
    Installed {
        entry: catalog::Entry,
    },
    Favorite {
        name: String,
        path: String,
        fingerprint: String,
    },
}

#[derive(Default)]
struct Session {
    last: u64,
    battle: Option<crate::battle::Receipt>,
    teams: Option<crate::teams::Receipt>,
    draft: Option<(u64, crate::mattermost::Preview)>,
    placed: Option<(u64, crate::mattermost::Receipt)>,
    pending: Option<(u64, button::Preview)>,
    restored: Option<(u64, outlook::Lease)>,
}

impl Session {
    fn dispatch(&mut self, request: Request) -> Result<(), Failure> {
        let battle = self.battle.take();
        let teams = self.teams.take();
        let draft = self.draft.take();
        let placed = self.placed.take();
        let previous = self.pending.take();
        let restored = self.restored.take();
        let Request {
            seq,
            expires,
            action,
        } = request;
        if seq <= self.last {
            return Err(Failure::Denied);
        }
        self.last = seq;
        check_deadline(expires)?;
        let target = |window, pid| Target {
            window,
            pid,
            expires,
        };

        match action {
            Action::Ping {} => Ok(()),
            Action::BattleCheck(message) => crate::battle::check(message, expires),
            Action::BattleDraft(message) => {
                self.battle = Some(crate::battle::draft(message, expires)?);
                Ok(())
            }
            Action::BattleSend(message) => {
                crate::battle::send(message, expires, battle.ok_or(Failure::Changed)?)
            }
            Action::TeamsSelect {
                window,
                pid,
                recipient,
                row,
                scope,
            } => crate::teams::select(target(window, pid), &recipient, &row, &scope),
            Action::TeamsCheck {
                window,
                pid,
                recipient,
                editor,
                scope,
            } => crate::teams::check(target(window, pid), recipient, editor, scope),
            Action::TeamsDraft(message) => {
                self.teams = Some(crate::teams::draft(message, expires)?);
                Ok(())
            }
            Action::TeamsSend(message) => {
                crate::teams::send(message, expires, teams.ok_or(Failure::Changed)?)
            }
            Action::Navigate {
                window,
                pid,
                operation,
                label,
                runtime_id,
                bounds,
            } => {
                crate::navigation::run(&target(window, pid), operation, &label, &runtime_id, bounds)
            }
            Action::Shortcut {
                window,
                pid,
                action,
            } => input::execute(&target(window, pid), action),
            Action::Preview {
                window,
                pid,
                label,
                bounds,
            } => {
                let preview = button::preview(&target(window, pid), &label, bounds)?;
                self.pending = Some((seq, preview));
                Ok(())
            }
            Action::Click {
                window,
                pid,
                preview,
            } => {
                let (_, button) = previous
                    .filter(|(id, _)| *id == preview)
                    .ok_or(Failure::Changed)?;
                button::invoke(&target(window, pid), button)
            }
            Action::Website { address } => launch::website(&address, expires),
            Action::Notepad { window, pid, text } => {
                crate::notepad::write(&target(window, pid), &text)
            }
            Action::Calculate { window, pid, keys } => {
                crate::calculator::press(&target(window, pid), &keys)
            }
            Action::Minimize { window, pid } => crate::activate::minimize(&target(window, pid)),
            Action::Write {
                window,
                pid,
                label,
                text,
                append,
            } => crate::field::write(&target(window, pid), &label, &text, append),
            Action::OutlookCheck(view) => view.check(expires),
            Action::OutlookNavigate(view) => view.navigate(expires),
            Action::OutlookRestore { window, pid } => {
                let lease = outlook::restore(&target(window, pid))?;
                self.restored = Some((seq, lease));
                Ok(())
            }
            Action::OutlookReturn {
                window,
                pid,
                restore,
            } => {
                let (_, lease) = restored
                    .filter(|(id, _)| *id == restore)
                    .ok_or(Failure::Changed)?;
                lease.minimize(&target(window, pid))
            }
            Action::MattermostPrepare {
                window,
                pid,
                recipient,
                body,
                workspace,
            } => {
                let approval = crate::mattermost::prepare(
                    &target(window, pid),
                    &recipient,
                    &body,
                    workspace.as_deref(),
                )?;
                self.draft = Some((seq, approval));
                Ok(())
            }
            Action::MattermostPlace {
                window,
                pid,
                preview,
                body,
                for_send,
            } => {
                let (_, approval) = draft
                    .filter(|(id, _)| *id == preview)
                    .ok_or(Failure::Changed)?;
                self.placed =
                    crate::mattermost::place(&target(window, pid), approval, &body, for_send)?
                        .map(|receipt| (preview, receipt));
                Ok(())
            }
            Action::MattermostSend {
                window,
                pid,
                preview,
                body,
            } => {
                let (_, receipt) = placed
                    .filter(|(id, _)| *id == preview)
                    .ok_or(Failure::Changed)?;
                receipt.submit(&target(window, pid), &body)
            }
            Action::Activate {
                window,
                pid,
                destination,
                owner,
                app,
            } => crate::activate::focus(&target(window, pid), &target(destination, owner), app),
            Action::Builtin { name } => launch::builtin(&name, expires),
            Action::Installed { entry } => catalog::launch(entry, expires),
            Action::Favorite {
                name,
                path,
                fingerprint,
            } => favorite::open(&name, &path, &fingerprint, expires),
        }
    }
}

pub(crate) fn serve(mut reader: impl Read, mut writer: impl Write) -> io::Result<()> {
    let mut session = Session::default();
    let mut buffer = [0; MAX_FRAME];
    loop {
        let mut header = [0; 4];
        if reader.read(&mut header[..1])? == 0 {
            return Ok(());
        }
        reader.read_exact(&mut header[1..])?;
        let length = u32::from_le_bytes(header) as usize;
        if !(1..=MAX_FRAME).contains(&length) {
            return Err(ErrorKind::InvalidData.into());
        }
        reader.read_exact(&mut buffer[..length])?;
        // A malformed frame invalidates the whole channel. Never log the payload.
        let request: Request =
            serde_json::from_slice(&buffer[..length]).map_err(|_| ErrorKind::InvalidData)?;
        let mut reply = [0; 9];
        reply[..8].copy_from_slice(&request.seq.to_le_bytes());
        reply[8] = session
            .dispatch(request)
            .err()
            .map_or(0, |error| error as u8);
        writer.write_all(&reply)?;
        if let Some((_, preview)) = &session.draft {
            let identity = preview.identity();
            writer.write_all(&(identity.len() as u16).to_le_bytes())?;
            writer.write_all(identity.as_bytes())?;
        }
        writer.flush()?;
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::now;

    #[test]
    fn reject_unknown_or_extra_fields_and_repeated_keys() {
        for action in [
            r#"{"battle_check":{"window":1,"pid":2,"recipient":"Alex Morgan","body":"hi","focus":true}}"#,
            r#"{"battle_draft":{"window":1,"pid":2,"recipient":"Alex Morgan","body":"hi","send":true}}"#,
            r#"{"battle_send":{"window":1,"pid":2,"recipient":"Alex Morgan"}}"#,
            r#"{"activate":{"window":1,"pid":2,"destination":3,"owner":4,"app":{"battle_chat":{"recipient":"Alex Morgan","body":"hi"}}}}"#,
            r#"{"teams_select":{"window":1,"pid":2,"recipient":"Alex Morgan","row":"menur7i","scope":"hash","body":"hello"}}"#,
            r#"{"teams_select":{"window":1,"pid":2,"recipient":"Alex Morgan","scope":"hash"}}"#,
            r#"{"teams_draft":{"window":1,"pid":2,"recipient":"Alex Morgan","editor":"test","body":"hello"}}"#,
            r#"{"teams_draft":{"window":1,"pid":2,"recipient":"Alex Morgan","editor":"test","scope":"hash","body":"hello","send":true}}"#,
            r#"{"teams_send":{"window":1,"pid":2,"recipient":"Alex Morgan","editor":"test","scope":"hash"}}"#,
            r#"{"teams_check":{"window":1,"pid":2,"recipient":"Alex Morgan","editor":"test","scope":"hash","body":"hello"}}"#,
            r#"{"mattermost_draft":{"window":1,"pid":1,"recipient":"Alice","body":"Hi"}}"#,
            r#"{"mattermost_place":{"window":1,"pid":1,"body":"Hi"}}"#,
            r#"{"mattermost_place":{"window":1,"pid":1,"preview":2,"body":"Hi","send":true}}"#,
            r#"{"mattermost_send":{"window":1,"pid":1,"body":"Hi"}}"#,
            r#"{"mattermost_send":{"window":1,"pid":1,"preview":2,"body":"Hi","recipient":"other"}}"#,
            r#"{"mattermost_send":{"window":1,"pid":1,"preview":2,"body":"Hi","for_send":true}}"#,
            r#"{"shell":{"name":"test"}}"#,
            r#"{"navigate":{"window":1,"pid":2,"operation":"invoke","label":"Send","runtime_id":"1.2","bounds":[1,1,5,5]}}"#,
            r#"{"navigate":{"window":1,"pid":2,"operation":"focus","label":"Search","bounds":[1,1,5,5]}}"#,
            r#"{"navigate":{"window":1,"pid":2,"operation":"focus","label":"Search","runtime_id":"1.2","bounds":[1,1,5,5],"text":"input"}}"#,
            r#"{"navigate":{"window":1,"pid":2,"operation":"picker","label":"Write a direct message","runtime_id":"1.2","bounds":[1,1,5,5],"recipient":"A"}}"#,
            r#"{"navigate":{"window":1,"pid":2,"operation":"people_focus","label":"Search for people","runtime_id":"1.2","bounds":[1,1,5,5],"query":"Ada"}}"#,
            r#"{"builtin":{"name":"notepad","arguments":""}}"#,
            r#"{"builtin":{"name":"notepad","name":"calculator"}}"#,
            r#"{"activate":{"window":1,"pid":2,"destination":3,"owner":4}}"#,
            r#"{"activate":{"window":1,"pid":2,"destination":3,"app":{"builtin":"notepad"}}}"#,
            r#"{"activate":{"window":1,"pid":2,"destination":3,"owner":4,"app":{"path":"app.exe"}}}"#,
            r#"{"activate":{"window":1,"pid":2,"destination":3,"owner":4,"app":{"builtin":"notepad"},"force":true}}"#,
            r#"{"shortcut":{"window":1,"pid":2,"action":"paste"}}"#,
            r#"{"notepad":{"window":1,"pid":2,"text":"note","save":true}}"#,
            r#"{"notepad":{"window":1,"pid":2,"text":"note","editor":10}}"#,
            r#"{"notepad":{"window":1,"pid":2,"text":"note","text":"other"}}"#,
            r#"{"notepad":{"window":1,"text":"note"}}"#,
            r#"{"click":{"window":1,"pid":2,"preview":1,"x":50}}"#,
            r#"{"ping":{},"website":{"address":"https://example.org"}}"#,
            r#"{"favorite":{"name":"app","fingerprint":"hash","path":"app.exe","args":""}}"#,
            r#"{"outlook_restore":{"window":1,"pid":2,"foreground":true}}"#,
            r#"{"outlook_navigate":{"window":1,"pid":2,"view":"compose"}}"#,
            r#"{"outlook_navigate":{"window":1,"pid":2,"view":"calendar","date":"today"}}"#,
            r#"{"outlook_check":{"window":1,"pid":2,"view":"mail","invoke":true}}"#,
            r#"{"outlook_check":{"window":1,"pid":2}}"#,
            r#"{"outlook_return":{"window":1,"pid":2}}"#,
            r#"{"outlook_return":{"window":1,"pid":2,"restore":3,"command":1}}"#,
        ] {
            assert!(serde_json::from_str::<Action>(action).is_err(), "{action}");
        }
    }

    #[test]
    fn battle_send_requires_its_own_fresh_draft_and_sequence() {
        let mut session = Session::default();
        let request = |seq| Request {
            seq,
            expires: now() + 3000,
            action: serde_json::from_str(
                r#"{"battle_send":{"window":0,"pid":0,"recipient":"Alex Morgan","body":"Hello"}}"#,
            )
            .unwrap(),
        };
        assert_eq!(session.dispatch(request(1)), Err(Failure::Changed));
        assert_eq!(session.dispatch(request(1)), Err(Failure::Denied));
        assert_eq!(session.dispatch(request(2)), Err(Failure::Changed));
    }

    #[test]
    fn teams_send_requires_a_receipt_and_rejects_duplicate_requests() {
        let mut session = Session::default();
        let request = |seq| {
            Request {
            seq,
            expires: now() + 3000,
            action: serde_json::from_str(r#"{"teams_send":{"window":0,"pid":0,"recipient":"Alex Morgan","editor":"new-message-11111111-2222-3333-4444-555555555555","scope":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA","body":"Hello"}}"#).unwrap()
        }
        };
        assert_eq!(session.dispatch(request(1)), Err(Failure::Changed));
        assert_eq!(session.dispatch(request(1)), Err(Failure::Denied));
        assert_eq!(session.dispatch(request(2)), Err(Failure::Changed));
    }

    #[test]
    fn navigation_requires_exact_control_evidence_and_a_live_target() {
        let mut session = Session::default();
        let request = |seq, operation, runtime_id| {
            let encoded = format!(
                r#"{{"navigate":{{"window":0,"pid":0,"operation":"{operation}","label":"Search","runtime_id":"{runtime_id}","bounds":[-100,10,-60,40]}}}}"#
            );
            Request {
                seq,
                expires: now() + 3000,
                action: serde_json::from_str(&encoded).unwrap(),
            }
        };
        for (i, op) in [
            "focus",
            "select",
            "expand",
            "collapse",
            "picker",
            "people_focus",
        ]
        .into_iter()
        .enumerate()
        {
            let seq = 2 * i as u64 + 1;
            assert_eq!(
                session.dispatch(request(seq, op, "1..3")),
                Err(Failure::Denied)
            );
            assert_eq!(
                session.dispatch(request(seq + 1, op, "1.2.3")),
                Err(Failure::Changed)
            );
            assert_eq!(
                session.dispatch(request(seq + 1, op, "1.2.3")),
                Err(Failure::Denied)
            );
        }
    }

    #[test]
    fn notepad_rejects_unsafe_text_missing_targets_and_replays() {
        let mut session = Session::default();
        let request = |seq, text: &str| Request {
            seq,
            expires: now() + 3000,
            action: Action::Notepad {
                window: 0,
                pid: 0,
                text: text.into(),
            },
        };
        assert_eq!(session.dispatch(request(1, "a\nb")), Err(Failure::Denied));
        assert_eq!(session.dispatch(request(2, "note")), Err(Failure::Changed));
        assert_eq!(session.dispatch(request(2, "note")), Err(Failure::Denied));
    }

    #[test]
    fn replay_expiration_and_unpaired_clicks_fail_closed() {
        let mut session = Session::default();
        let ping = |seq, expires| Request {
            seq,
            expires,
            action: Action::Ping {},
        };
        assert!(session.dispatch(ping(1, now() + 3000)).is_ok());
        assert_eq!(
            session.dispatch(ping(1, now() + 3000)),
            Err(Failure::Denied)
        );
        assert_eq!(session.dispatch(ping(2, now())), Err(Failure::Expired));
        assert_eq!(session.dispatch(ping(3, u64::MAX)), Err(Failure::Expired));
        assert_eq!(
            session.dispatch(Request {
                seq: 4,
                expires: now() + 3000,
                action: Action::Click {
                    window: 1,
                    pid: 1,
                    preview: 1
                }
            }),
            Err(Failure::Changed)
        );
    }

    #[test]
    fn mattermost_writes_require_a_fresh_preview() {
        let mut session = Session::default();
        for seq in 1..=2 {
            let action = Action::MattermostPlace {
                window: 1,
                pid: 1,
                preview: 1,
                body: "Hello".into(),
                for_send: seq == 2,
            };
            assert_eq!(
                session.dispatch(Request {
                    seq,
                    expires: now() + 3000,
                    action
                }),
                Err(Failure::Changed)
            );
        }
    }

    #[test]
    fn mattermost_submission_requires_a_fresh_sendable_draft() {
        let mut session = Session::default();
        let default_draft = r#"{"mattermost_place":{"window":1,"pid":2,"preview":3,"body":"Hi"}}"#;
        assert!(matches!(
            serde_json::from_str::<Action>(default_draft),
            Ok(Action::MattermostPlace {
                for_send: false,
                ..
            })
        ));
        let send = |seq| Request {
            seq,
            expires: now() + 3000,
            action: serde_json::from_str(
                r#"{"mattermost_send":{"window":1,"pid":2,"preview":3,"body":"Hi"}}"#,
            )
            .unwrap(),
        };
        assert_eq!(session.dispatch(send(4)), Err(Failure::Changed));
        assert_eq!(session.dispatch(send(4)), Err(Failure::Denied));
        assert_eq!(session.dispatch(send(5)), Err(Failure::Changed));
    }

    #[test]
    fn outlook_view_requires_a_live_window_and_single_fresh_request() {
        for command in ["outlook_check", "outlook_navigate"] {
            for view in ["mail", "calendar", "today"] {
                let mut session = Session::default();
                let action = format!(r#"{{"{command}":{{"window":0,"pid":0,"view":"{view}"}}}}"#);
                let request = |seq, expires| Request {
                    seq,
                    expires,
                    action: serde_json::from_str(&action).unwrap(),
                };
                assert_eq!(session.dispatch(request(1, now())), Err(Failure::Expired));
                assert_eq!(
                    session.dispatch(request(2, now() + 3000)),
                    Err(Failure::Changed)
                );
                assert_eq!(
                    session.dispatch(request(2, now() + 3000)),
                    Err(Failure::Denied)
                );
            }
        }
    }

    #[test]
    fn outlook_return_requires_a_successful_paired_restore() {
        let mut session = Session::default();
        let action = serde_json::from_str(r#"{"outlook_restore":{"window":0,"pid":0}}"#).unwrap();
        assert_eq!(
            session.dispatch(Request {
                seq: 1,
                expires: now() + 3000,
                action
            }),
            Err(Failure::Changed)
        );
        let action =
            serde_json::from_str(r#"{"outlook_return":{"window":1,"pid":1,"restore":1}}"#).unwrap();
        assert_eq!(
            session.dispatch(Request {
                seq: 2,
                expires: now() + 3000,
                action
            }),
            Err(Failure::Changed)
        );
    }

    #[test]
    fn truncated_or_oversized_frames_stop_the_session() {
        for bytes in [
            &[1u8, 0, 0][..],
            &[2, 0, 0, 0, b'{'],
            &[0; 4],
            &[255; 4],
            &[1, 0, 0, 0, 255],
        ] {
            let mut reply = Vec::new();
            assert!(serve(bytes, &mut reply).is_err());
            assert!(reply.is_empty());
        }
    }
}
