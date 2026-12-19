//! Only the detached direct-chat surface is supported. The message list
//! at conversation[0] must never be enumerated, even during verification.
use super::identity;
use crate::{Failure, Target, activate, check_deadline, input};
use windows::Win32::{
    Foundation::HWND,
    System::{Com::IDispatch, Variant::VARIANT},
    UI::{
        Accessibility::*,
        Controls::{
            STATE_SYSTEM_FOCUSABLE, STATE_SYSTEM_INVISIBLE, STATE_SYSTEM_OFFSCREEN,
            STATE_SYSTEM_UNAVAILABLE,
        },
        WindowsAndMessaging::*,
    },
};
use windows::core::{BSTR, Interface, PCWSTR, w};

pub(super) const PLACEHOLDER: &str = "Type a message…";
const BLOCKED: u32 = STATE_SYSTEM_INVISIBLE.0
    | STATE_SYSTEM_OFFSCREEN.0
    | STATE_SYSTEM_UNAVAILABLE.0
    | STATE_SYSTEM_PROTECTED;

fn changed(_: windows::core::Error) -> Failure {
    Failure::Changed
}

fn renderer(target: &Target) -> Result<HWND, Failure> {
    check_deadline(target.expires)?;
    let window = target.hwnd();
    let mut caption = [0; 64];
    let class = w!("Chrome_RenderWidgetHostHWND");
    // SAFETY: A bounded UTF-16 buffer and handles checked by the OS. Require one
    // direct renderer in this exact visible, unowned window and the same process.
    unsafe {
        let length = GetWindowTextW(window, &mut caption) as usize;
        if activate::eligible(target, false)? != "Chrome_WidgetWin_0"
            || !caption[..length]
                .iter()
                .copied()
                .eq("Battle.net - Chats and Groups".encode_utf16())
        {
            return Err(Failure::Changed);
        }
        let host = FindWindowExW(Some(window), None, class, PCWSTR::null()).map_err(changed)?;
        if activate::owner(host)? != target.pid
            || !IsWindowVisible(host).as_bool()
            || FindWindowExW(Some(window), Some(host), class, PCWSTR::null()).is_ok()
        {
            return Err(Failure::Changed);
        }
        Ok(host)
    }
}

struct Node(IAccessible);

impl Node {
    fn checked(object: IAccessible, role: u32) -> Result<Self, Failure> {
        let node = Self(object);
        // SAFETY: CHILDID_SELF only. The variant owns any data returned by COM.
        let actual = unsafe { node.0.get_accRole(&0.into()) }.map_err(changed)?;
        if u32::try_from(&actual).map_err(changed)? != role || node.state()? & BLOCKED != 0 {
            return Err(Failure::Changed);
        }
        Ok(node)
    }

    fn document(host: HWND) -> Result<Self, Failure> {
        let mut object = None::<IAccessible>;
        // SAFETY: An Option<IAccessible> uses a nullable COM pointer. The requested IID
        // matches the output interface and ownership transfers only on success.
        unsafe {
            AccessibleObjectFromWindow(
                host,
                OBJID_CLIENT.0 as u32,
                &IAccessible::IID,
                (&raw mut object).cast(),
            )
            .map_err(changed)?;
        }
        Self::checked(object.ok_or(Failure::Changed)?, ROLE_SYSTEM_DOCUMENT)
    }

    fn child(&self, index: i32, role: u32) -> Result<Self, Failure> {
        let mut output = [VARIANT::default()];
        let mut count = 0;
        // SAFETY: One initialized variant for the requested zero-based child. Resolve
        // only full accessibility objects. Do not interpret child IDs as pointers.
        unsafe { AccessibleChildren(&self.0, index, &mut output, &mut count) }.map_err(changed)?;
        if count != 1 {
            return Err(Failure::Changed);
        }
        Self::checked(
            IDispatch::try_from(&output[0])
                .and_then(|dispatch| dispatch.cast())
                .map_err(changed)?,
            role,
        )
    }

    fn state(&self) -> Result<u32, Failure> {
        // SAFETY: The live object is queried for its own state only.
        let state = unsafe { self.0.get_accState(&0.into()) }.map_err(changed)?;
        u32::try_from(&state).map_err(changed)
    }

    fn count(&self) -> Result<i32, Failure> {
        // SAFETY: Read only the child count of this live object.
        unsafe { self.0.accChildCount() }.map_err(changed)
    }

    fn named(&self, expected: &str) -> Result<(), Failure> {
        // SAFETY: Query the bound object's own name. Compare exact UTF-16 code units.
        let name = unsafe { self.0.get_accName(&0.into()) }.map_err(changed)?;
        if !name.iter().copied().eq(expected.encode_utf16()) {
            return Err(Failure::Changed);
        }
        Ok(())
    }

    fn button(&self, index: i32, label: &str) -> Result<Self, Failure> {
        let button = self.child(index, ROLE_SYSTEM_PUSHBUTTON)?;
        button.named(label)?;
        Ok(button)
    }
}

#[derive(Clone, Copy, PartialEq)]
pub(super) struct Identity {
    host: HWND,
    document: i32,
    header: i32,
    field: i32,
}

pub(super) struct Editor {
    pub(super) identity: Identity,
    document: Node,
    header: Node,
    field: Node,
}

impl Editor {
    pub(super) fn read(target: &Target, recipient: &str) -> Result<Self, Failure> {
        let host = renderer(target)?;
        let document = Node::document(host)?;
        let chat = document
            .child(0, ROLE_SYSTEM_APPLICATION)?
            .child(0, ROLE_SYSTEM_APPLICATION)?;
        let header = chat.button(1, recipient)?;
        chat.child(2, ROLE_SYSTEM_GRAPHIC)?;
        chat.child(3, ROLE_SYSTEM_STATICTEXT)?;
        chat.button(4, "Add People")?;
        chat.button(5, "Open chat in a new window")?;
        chat.button(6, "Join Voice Chat")?;
        let conversation = chat.child(7, ROLE_SYSTEM_GROUPING)?;
        let controls = conversation
            .child(1, ROLE_SYSTEM_GROUPING)?
            .child(0, ROLE_SYSTEM_GROUPING)?;
        let field = controls.child(0, ROLE_SYSTEM_TEXT)?;
        let icons = controls.child(2, ROLE_SYSTEM_GROUPING)?;
        icons.button(0, "Insert GIF")?;
        icons.button(1, "Insert Emoji")?;
        if conversation.count()? != 2
            || controls.count()? != 3
            || field.state()? & (STATE_SYSTEM_FOCUSABLE.0 | STATE_SYSTEM_READONLY)
                != STATE_SYSTEM_FOCUSABLE.0
            || !identity::editable(&field.0)?
        {
            return Err(Failure::Changed);
        }
        let identity = Identity {
            host,
            document: identity::id(&document.0, host)?,
            header: identity::id(&header.0, host)?,
            field: identity::id(&field.0, host)?,
        };
        header.named(recipient)?;
        check_deadline(target.expires)?;
        Ok(Self {
            identity,
            document,
            header,
            field,
        })
    }

    pub(super) fn contains(&self, expected: &str) -> Result<bool, Failure> {
        if self.field.count()? != 1 {
            return Ok(false);
        }
        let Ok(text) = self.field.child(0, ROLE_SYSTEM_STATICTEXT) else {
            return Ok(false);
        };
        // Chromium exposes the placeholder as generated, non-editable text.
        // Stop before reading any user-authored draft, including a typed hint.
        if text.count()? != 0 || (expected == PLACEHOLDER && identity::editable(&text.0)?) {
            return Ok(false);
        }
        // SAFETY: The only value queried is the verified direct-chat composer.
        let value = unsafe { self.field.0.get_accValue(&0.into()) }.map_err(changed)?;
        Ok(value.iter().copied().eq(expected.encode_utf16()) && text.named(expected).is_ok())
    }

    pub(super) fn take_focus(&self, target: &Target) -> Result<(), Failure> {
        target.check()?;
        // SAFETY: Focus only the verified text field. No click, keystroke, or default action.
        unsafe { self.field.0.accSelect(SELFLAG_TAKEFOCUS as i32, &0.into()) }.map_err(changed)
    }

    fn check_focus(&self) -> Result<(), Failure> {
        // SAFETY: The document must report the very same focused object as the editor.
        let focus = unsafe { self.document.0.accFocus() }.map_err(changed)?;
        let focused: IAccessible = IDispatch::try_from(&focus)
            .and_then(|dispatch| dispatch.cast())
            .map_err(changed)?;
        if identity::id(&focused, self.identity.host)? != self.identity.field
            || self.field.state()? & STATE_SYSTEM_FOCUSED == 0
        {
            return Err(Failure::Changed);
        }
        Ok(())
    }

    pub(super) fn focused(&self, target: &Target, recipient: &str) -> Result<(), Failure> {
        self.header.named(recipient)?;
        self.check_focus()?;
        let window = input::focused_child(target)?;
        if window != target.hwnd() && window != self.identity.host {
            return Err(Failure::Changed);
        }
        target.check()
    }

    pub(super) fn write(&self, body: &str) -> Result<(), Failure> {
        // SAFETY: Called once after the foreground, recipient, editor and empty
        // placeholder checks. Never retry a failed write with simulated typing.
        unsafe { self.field.0.put_accValue(&0.into(), &BSTR::from(body)) }
            .map_err(|_| Failure::Compose)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use windows::Win32::System::Com::{COINIT_MULTITHREADED, CoInitializeEx, CoUninitialize};

    #[test]
    fn receipt_rejects_expiration_and_replaced_chat_or_editor() {
        let identity = Identity {
            host: HWND::default(),
            document: 1,
            header: 2,
            field: 3,
        };
        let receipt = super::super::Receipt {
            proof: [7; 32],
            identity,
            expires: 100,
        };
        assert!(receipt.matches([7; 32], identity, 99));
        assert!(!receipt.matches([7; 32], identity, 100));
        assert!(!receipt.matches([8; 32], identity, 99));
        for replacement in [
            Identity {
                document: 4,
                ..identity
            },
            Identity {
                header: 4,
                ..identity
            },
            Identity {
                field: 4,
                ..identity
            },
        ] {
            assert!(!receipt.matches([7; 32], replacement, 99));
        }
    }

    #[test]
    #[ignore = "Read-only diagnostic. Requires a visible detached Battle.net chat with empty composer. Never activates or types."]
    fn read_only_detached_chat() {
        fn probe() -> Result<(), Failure> {
            // SAFETY: Lookup only. No focus, default action, write or input.
            let window = unsafe {
                FindWindowW(
                    w!("Chrome_WidgetWin_0"),
                    w!("Battle.net - Chats and Groups"),
                )
            }
            .map_err(changed)?;
            let target = Target {
                window: window.0 as isize,
                pid: activate::owner(window)?,
                expires: crate::now() + 5000,
            };
            let process = activate::process(target.pid)?;
            let path = activate::image(*process)?;
            let _image = super::super::pin(&target, &path)?;
            let document = Node::document(renderer(&target)?)?;
            let header = document
                .child(0, ROLE_SYSTEM_APPLICATION)?
                .child(0, ROLE_SYSTEM_APPLICATION)?
                .child(1, ROLE_SYSTEM_PUSHBUTTON)?;
            // SAFETY: Only this button's display name is used in memory. Never print it.
            let recipient = unsafe { header.0.get_accName(&0.into()) }
                .map_err(changed)?
                .to_string();
            let _preflight = super::super::preflight(&target, &path, &recipient)?;
            let editor = Editor::read(&target, &recipient)?;
            assert!(editor.identity == Editor::read(&target, &recipient)?.identity);
            assert!(Editor::read(&target, &format!("{recipient}x")).is_err());
            if editor.field.state()? & STATE_SYSTEM_FOCUSED != 0 {
                editor.check_focus()?;
            }
            Ok(())
        }
        // SAFETY: A matched COM apartment on the current test thread.
        unsafe {
            CoInitializeEx(None, COINIT_MULTITHREADED).ok().unwrap();
            let result = probe();
            CoUninitialize();
            result.unwrap();
        }
    }
}
