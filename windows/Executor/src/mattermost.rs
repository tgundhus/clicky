mod picker;
mod submission;

pub(crate) use submission::Receipt;

use crate::{Failure, Target};
use regex::Regex;
use sha2::{Digest, Sha256};
use std::{
    sync::LazyLock,
    thread,
    time::{Duration, Instant},
};
use windows::Win32::{
    Foundation::{E_FAIL, HANDLE},
    System::{
        Com::{CLSCTX_INPROC_SERVER, CoCreateInstance},
        Threading::{PROCESS_NAME_WIN32, QueryFullProcessImageNameW},
        Variant::VT_BSTR,
    },
    UI::{Accessibility::*, WindowsAndMessaging::GetClassNameW},
};
use windows::core::{BSTR, Owned, PWSTR, Result as ComResult};

const LINK_PREFIX: &str = "sidebarItem_";
const HEADER: &str = "channelHeaderDropdownButton";
const COMPOSER: &str = "post_textbox";
const NEW_MESSAGE: &str = "newDirectMessageButton";
const NEW_MESSAGE_NAME: &str = "Write a direct message";
const IMAGE: &str = r"C:\Program Files\Mattermost\Mattermost.exe";

fn username(name: &str) -> bool {
    name.len() <= 64
        && !["all", "channel", "here", "everyone"]
            .iter()
            .any(|team| name.eq_ignore_ascii_case(team))
        && name
            .as_bytes()
            .first()
            .is_some_and(u8::is_ascii_alphanumeric)
        && name
            .bytes()
            .all(|byte| byte.is_ascii_alphanumeric() || b"._-".contains(&byte))
}

fn display_name(name: &str) -> bool {
    static NAME: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(r"\A[\pL\pN][\pL\pN\pM.'’_-]*(?: [\pL\pN][\pL\pN\pM.'’_-]*){0,4}\z")
            .expect("fixed display name pattern")
    });
    NAME.is_match(name)
}

fn valid_request(recipient: &str, body: &str) -> bool {
    recipient.encode_utf16().count() <= 80
        && recipient
            .strip_prefix('@')
            .map_or_else(|| display_name(recipient), username)
        && body.encode_utf16().count() <= 500
        && !body.trim().is_empty()
        && !body.trim_start().starts_with('/')
        && !body.chars().any(|ch| {
            ch.is_control()
                || matches!(ch, '\u{200b}' | '\u{200e}' | '\u{200f}' | '\u{2028}'..='\u{202e}'
                    | '\u{2066}'..='\u{2069}' | '\u{feff}')
        })
}

// Only the foreground app's own sidebar may supply a DM destination.
// The link stays local. Only a validated workspace and handle can enter a preview.
fn direct_username(url: &str) -> Option<&str> {
    static DIRECT: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(concat!(
            r"\Ahttps://(?:[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\.)*",
            r"[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?/",
            r"[a-z0-9][a-z0-9_-]{0,63}/messages/@([a-z0-9][a-z0-9._-]{0,63})\z"
        ))
        .expect("fixed direct message route")
    });
    let handle = DIRECT.captures(url)?.get(1)?.as_str();
    username(handle).then_some(handle)
}

#[derive(Clone, Copy, Debug, PartialEq)]
enum Labels {
    NameOrHandle,
    HandleOnly,
}

#[derive(PartialEq)]
struct Contact {
    id: String,
    display: String,
    url: String,
    pid: u32,
    labels: Labels,
}

impl Contact {
    fn matches(&self, recipient: &str) -> bool {
        let Some(user) = direct_username(&self.url) else {
            return false;
        };
        self.id.strip_prefix(LINK_PREFIX).is_some_and(|suffix| {
            !suffix.is_empty()
                && suffix.len() <= 64
                && suffix.bytes().all(|byte| byte.is_ascii_alphanumeric())
        }) && match recipient.strip_prefix('@') {
            Some(requested) => user.eq_ignore_ascii_case(requested),
            None => self.display.to_lowercase() == recipient.to_lowercase(),
        }
    }

    fn handle_matches(&self, value: &str) -> bool {
        direct_username(&self.url)
            .is_some_and(|user| user.eq_ignore_ascii_case(value.strip_prefix('@').unwrap_or(value)))
    }

    fn named(&self, value: &str) -> bool {
        self.handle_matches(value)
            || (self.labels == Labels::NameOrHandle
                && display_name(&self.display)
                && self.display.to_lowercase() == value.to_lowercase())
    }

    fn active(&self, header: &str, prompt: &str) -> bool {
        header
            .strip_suffix(" channel menu")
            .is_some_and(|name| self.named(name))
            && prompt.strip_prefix("Write to ").is_some_and(|name| {
                (self.labels == Labels::NameOrHandle || name.starts_with('@')) && self.named(name)
            })
    }
}

fn unique_contact(contacts: &[Contact], recipient: &str) -> Result<(usize, Labels), Failure> {
    let index = contacts
        .iter()
        .position(|contact| contact.matches(recipient))
        .ok_or(Failure::NoContact)?;
    let selected = &contacts[index];
    let mut labels = Labels::NameOrHandle;
    for (other, candidate) in contacts.iter().enumerate() {
        if other == index {
            continue;
        }
        if candidate.id == selected.id
            || selected.handle_matches(&candidate.display)
            || direct_username(&candidate.url).is_some_and(|user| selected.named(user))
        {
            return Err(Failure::Ambiguous);
        }
        if selected.named(&candidate.display) {
            // An explicit correction can disambiguate equal display names only
            // if both live controls independently expose the unique handle.
            if !recipient.starts_with('@')
                || candidate.pid != selected.pid
                || candidate.workspace() != selected.workspace()
            {
                return Err(Failure::Ambiguous);
            }
            labels = Labels::HandleOnly;
        }
    }
    Ok((index, labels))
}

// A request from another app can arrive before Glide has a workspace hint.
// Pin the first observed server/team even if we need to search for the user.
fn pin_workspace(contacts: &[Contact], expected: &mut Option<String>) -> Result<(), Failure> {
    let mut routes = contacts.iter().filter_map(Contact::workspace);
    let Some(first) = routes.next() else {
        return if expected.is_none() {
            Ok(())
        } else {
            Err(Failure::Changed)
        };
    };
    if expected
        .as_ref()
        .is_some_and(|w| !first.eq_ignore_ascii_case(w))
        || routes.any(|w| !first.eq_ignore_ascii_case(w))
    {
        return Err(Failure::Changed);
    }
    expected.get_or_insert_with(|| first.to_owned());
    Ok(())
}

fn mattermost_process(pid: u32) -> Result<Owned<HANDLE>, Failure> {
    // Pin the unelevated app or renderer through the UIA operation.
    let process = crate::activate::process(pid)?;
    let mut image = [0u16; 512];
    let mut length = image.len() as u32;
    // SAFETY: length gives the actual capacity of this writable UTF-16 buffer.
    unsafe {
        QueryFullProcessImageNameW(
            *process,
            PROCESS_NAME_WIN32,
            PWSTR(image.as_mut_ptr()),
            &mut length,
        )
        .map_err(|_| Failure::Denied)?;
    }
    let path = String::from_utf16(&image[..length as usize]).map_err(|_| Failure::Denied)?;
    if !path.eq_ignore_ascii_case(IMAGE) {
        return Err(Failure::Denied);
    }
    Ok(process)
}

struct Window {
    client: IUIAutomation2,
    root: IUIAutomationElement,
}

enum Controls {
    Sidebar,
    Active,
    NewMessage,
}

impl Window {
    fn bind(target: &Target) -> ComResult<Self> {
        let mut class = [0u16; 64];
        // SAFETY: Target was checked against the foreground HWND. All UIA objects
        // stay on the executor's COM-initialized thread. No global desktop search.
        unsafe {
            let length = GetClassNameW(target.hwnd(), &mut class) as usize;
            if !class[..length]
                .iter()
                .copied()
                .eq("Chrome_WidgetWin_1".encode_utf16())
            {
                return Err(E_FAIL.into());
            }
            let client: IUIAutomation2 =
                CoCreateInstance(&CUIAutomation8, None, CLSCTX_INPROC_SERVER)?;
            client.SetConnectionTimeout(750)?;
            client.SetTransactionTimeout(750)?;
            client.SetAutoSetFocus(false)?;
            let root = client.ElementFromHandle(target.hwnd())?;
            if root.CurrentProcessId()? as u32 != target.pid
                || root.CurrentNativeWindowHandle()? != target.hwnd()
            {
                return Err(E_FAIL.into());
            }
            Ok(Self { client, root })
        }
    }

    fn controls(&self, query: Controls) -> ComResult<Vec<IUIAutomationElement>> {
        // SAFETY: These are owned COM interfaces and initialized property variants.
        // Search only sidebar links or the fixed Mattermost IDs, never message text.
        unsafe {
            let cache = self.client.CreateCacheRequest()?;
            for property in [
                UIA_NamePropertyId,
                UIA_AutomationIdPropertyId,
                UIA_ProcessIdPropertyId,
                UIA_ControlTypePropertyId,
                UIA_IsEnabledPropertyId,
                UIA_IsOffscreenPropertyId,
                UIA_IsPasswordPropertyId,
            ] {
                cache.AddProperty(property)?;
            }
            let condition = match query {
                Controls::NewMessage => self
                    .client
                    .CreatePropertyCondition(UIA_AutomationIdPropertyId, &NEW_MESSAGE.into())?,
                Controls::Sidebar => {
                    cache.AddProperty(UIA_ValueValuePropertyId)?;
                    cache.AddProperty(UIA_LegacyIAccessibleValuePropertyId)?;
                    let link = self.client.CreatePropertyCondition(
                        UIA_ControlTypePropertyId,
                        &UIA_HyperlinkControlTypeId.0.into(),
                    )?;
                    let id = self.client.CreatePropertyConditionEx(
                        UIA_AutomationIdPropertyId,
                        &LINK_PREFIX.into(),
                        PropertyConditionFlags_MatchSubstring,
                    )?;
                    self.client.CreateAndCondition(&link, &id)?
                }
                Controls::Active => {
                    cache.AddProperty(UIA_HelpTextPropertyId)?;
                    cache.AddProperty(UIA_FullDescriptionPropertyId)?;
                    cache.AddProperty(UIA_LegacyIAccessibleDescriptionPropertyId)?;
                    let header = self
                        .client
                        .CreatePropertyCondition(UIA_AutomationIdPropertyId, &HEADER.into())?;
                    let editor = self
                        .client
                        .CreatePropertyCondition(UIA_AutomationIdPropertyId, &COMPOSER.into())?;
                    self.client.CreateOrCondition(&header, &editor)?
                }
            };
            let matches = self
                .root
                .FindAllBuildCache(TreeScope_Descendants, &condition, &cache)?;
            let count = matches.Length()?;
            if !(0..=512).contains(&count) {
                return Err(E_FAIL.into());
            }
            (0..count).map(|index| matches.GetElement(index)).collect()
        }
    }
}

fn cached_text(element: &IUIAutomationElement, property: UIA_PROPERTY_ID) -> ComResult<String> {
    // SAFETY: The requested property is in this element's cache. Missing patterns
    // have a non-BSTR "not supported" value and are never coerced into strings.
    let value = unsafe { element.GetCachedPropertyValue(property)? };
    if value.vt() != VT_BSTR {
        return Ok(String::new());
    }
    Ok(BSTR::try_from(&value)?.to_string())
}

fn visible(element: &IUIAutomationElement) -> ComResult<bool> {
    // SAFETY: These cached attributes all come from the current bounded query.
    unsafe {
        Ok(!element.CachedIsOffscreen()?.as_bool()
            && element.CachedIsEnabled()?.as_bool()
            && !element.CachedIsPassword()?.as_bool())
    }
}

fn find_contact(
    window: &Window,
    recipient: &str,
    workspace: &mut Option<String>,
) -> Result<(Contact, IUIAutomationElement), Failure> {
    let mut links = window
        .controls(Controls::Sidebar)
        .map_err(|_| Failure::Compose)?;
    let read = |link: &IUIAutomationElement| -> ComResult<Contact> {
        let mut url = cached_text(link, UIA_ValueValuePropertyId)?;
        if url.is_empty() {
            url = cached_text(link, UIA_LegacyIAccessibleValuePropertyId)?;
        }
        // SAFETY: Cached fields are read only on this query's owned hyperlink.
        unsafe {
            Ok(Contact {
                id: link.CachedAutomationId()?.to_string(),
                display: link.CachedName()?.to_string(),
                pid: link.CachedProcessId()? as u32,
                url,
                labels: Labels::NameOrHandle,
            })
        }
    };
    let mut contacts = links
        .iter()
        .map(read)
        .collect::<ComResult<Vec<_>>>()
        .map_err(|_| Failure::Compose)?;
    pin_workspace(&contacts, workspace)?;
    let (index, labels) = unique_contact(&contacts, recipient)?;
    contacts[index].labels = labels;
    if !visible(&links[index]).map_err(|_| Failure::Compose)? {
        return Err(Failure::NoContact);
    }
    Ok((contacts.swap_remove(index), links.swap_remove(index)))
}

fn open_contact(
    target: &Target,
    contact: &Contact,
    link: &IUIAutomationElement,
) -> Result<(), Failure> {
    // SAFETY: This is a live UIA element from the bound app's own sidebar.
    unsafe {
        let url = link
            .GetCurrentPatternAs::<IUIAutomationValuePattern>(UIA_ValuePatternId)
            .and_then(|value| value.CurrentValue())
            .or_else(|_| {
                link.GetCurrentPatternAs::<IUIAutomationLegacyIAccessiblePattern>(
                    UIA_LegacyIAccessiblePatternId,
                )?
                .CurrentValue()
            })
            .map_err(|_| Failure::Changed)?;
        if url != contact.url
            || link.CurrentProcessId().map_err(|_| Failure::Changed)? as u32 != contact.pid
            || link
                .CurrentIsOffscreen()
                .map_err(|_| Failure::Changed)?
                .as_bool()
            || !link
                .CurrentIsEnabled()
                .map_err(|_| Failure::Changed)?
                .as_bool()
            || link.CurrentControlType().map_err(|_| Failure::Changed)?
                != UIA_HyperlinkControlTypeId
            || link.CurrentAutomationId().map_err(|_| Failure::Changed)? != contact.id
            || link.CurrentName().map_err(|_| Failure::Changed)? != contact.display
        {
            return Err(Failure::Changed);
        }
    }
    navigate(target, link)
}

fn new_message_button(window: &Window) -> ComResult<Option<(IUIAutomationElement, u32)>> {
    let controls = window.controls(Controls::NewMessage)?;
    if controls.is_empty() {
        return Ok(None);
    }
    let [button] = controls.as_slice() else {
        return Err(E_FAIL.into());
    };
    // SAFETY: The role and labels were read together in the current UIA query.
    unsafe {
        if !visible(button)?
            || button.CachedAutomationId()? != NEW_MESSAGE
            || button.CachedControlType()? != UIA_ButtonControlTypeId
            || button.CachedName()? != NEW_MESSAGE_NAME
        {
            return Err(E_FAIL.into());
        }
        Ok(Some((button.clone(), button.CachedProcessId()? as u32)))
    }
}

pub(crate) fn navigate_picker(
    target: &Target,
    operation: crate::navigation::Operation,
    observed: &crate::navigation::Observation<'_>,
) -> Result<(), Failure> {
    target.check()?;
    let _app = mattermost_process(target.pid)?;
    let window = Window::bind(target).map_err(|_| Failure::Denied)?;
    match operation {
        crate::navigation::Operation::PeopleFocus => {
            picker::focus_people(&window, target, observed)?
        }
        crate::navigation::Operation::Picker => {
            if !open_picker(target, &window, Some(observed))? {
                return Err(Failure::Changed);
            }
        }
        _ => return Err(Failure::Denied),
    }
    target.check()
}

fn open_picker(
    target: &Target,
    window: &Window,
    observed: Option<&crate::navigation::Observation<'_>>,
) -> Result<bool, Failure> {
    target.check()?;
    let Some((before, pid)) = new_message_button(window).map_err(|_| Failure::Changed)? else {
        return Ok(false);
    };
    let _renderer = mattermost_process(pid)?;
    if observed.is_some() {
        picker::require_closed(window)?;
    }
    let (current, current_pid) = new_message_button(window)
        .map_err(|_| Failure::Changed)?
        .ok_or(Failure::Changed)?;
    // SAFETY: Both are verified New DM buttons from this same client and HWND.
    let same = unsafe { window.client.CompareElements(&before, &current) }
        .map_err(|_| Failure::Changed)?;
    if pid != current_pid || !same.as_bool() {
        return Err(Failure::Changed);
    }
    if let Some(expected) = observed {
        expected
            .check(&window.client, &current)
            .map_err(|_| Failure::Changed)?;
    }
    navigate(target, &current)?;
    if observed.is_some() {
        picker::verify_empty(window, target, pid)?;
    }
    Ok(true)
}

fn navigate(target: &Target, item: &IUIAutomationElement) -> Result<(), Failure> {
    // SAFETY: Only a verified DM link, New DM button or picker control reaches this function.
    // The legacy action is available only before the first invocation attempt.
    unsafe {
        if let Ok(invoke) =
            item.GetCurrentPatternAs::<IUIAutomationInvokePattern>(UIA_InvokePatternId)
        {
            target.check()?;
            invoke.Invoke().map_err(|_| Failure::Compose)
        } else {
            let accessible = item
                .GetCurrentPatternAs::<IUIAutomationLegacyIAccessiblePattern>(
                    UIA_LegacyIAccessiblePatternId,
                )
                .map_err(|_| Failure::Compose)?;
            target.check()?;
            accessible.DoDefaultAction().map_err(|_| Failure::Compose)
        }
    }
}

fn active_editor(window: &Window, contact: &Contact) -> ComResult<Option<IUIAutomationElement>> {
    let controls = window.controls(Controls::Active)?;
    let mut header = None;
    let mut editor = None;
    let mut prompt = String::new();
    for control in controls {
        // SAFETY: All fields were fetched together in this fresh UIA snapshot.
        unsafe {
            if !visible(&control)? || control.CachedProcessId()? as u32 != contact.pid {
                continue;
            }
            let name = control.CachedName()?.to_string();
            let role = control.CachedControlType()?;
            match control.CachedAutomationId()?.to_string().as_str() {
                HEADER if role == UIA_ButtonControlTypeId && header.is_none() => {
                    header = Some(name)
                }
                COMPOSER if role == UIA_EditControlTypeId && editor.is_none() => {
                    prompt = if name.is_empty() {
                        let mut description = cached_text(&control, UIA_FullDescriptionPropertyId)?;
                        if description.is_empty() {
                            description =
                                cached_text(&control, UIA_LegacyIAccessibleDescriptionPropertyId)?;
                        }
                        if description.is_empty() {
                            control.CachedHelpText()?.to_string()
                        } else {
                            description
                        }
                    } else {
                        name
                    };
                    editor = Some(control);
                }
                _ => return Err(E_FAIL.into()),
            }
        }
    }
    Ok(editor.filter(|_| header.is_some_and(|name| contact.active(&name, &prompt))))
}

fn wait_for_editor(
    window: &Window,
    target: &Target,
    contact: &Contact,
) -> Result<IUIAutomationElement, Failure> {
    let deadline = Instant::now() + Duration::from_millis(1500);
    let mut previous: Option<IUIAutomationElement> = None;
    while Instant::now() < deadline {
        target.check()?;
        let current = active_editor(window, contact).map_err(|_| Failure::Compose)?;
        if let (Some(before), Some(after)) = (&previous, &current) {
            // SAFETY: Both elements belong to this same UIA client. Wait for
            // the destination to settle before accepting the editor's runtime ID.
            if unsafe { window.client.CompareElements(before, after) }
                .map_err(|_| Failure::Changed)?
                .as_bool()
            {
                return Ok(after.clone());
            }
        }
        previous = current;
        thread::sleep(Duration::from_millis(40));
    }
    Err(Failure::Compose)
}

fn place_draft(
    window: &Window,
    target: &Target,
    contact: &Contact,
    editor: &IUIAutomationElement,
    body: &str,
) -> Result<(), Failure> {
    let text = BSTR::from(body);
    let verify = || {
        let current = active_editor(window, contact)
            .map_err(|_| Failure::Compose)?
            .ok_or(Failure::Changed)?;
        // SAFETY: Compare two live elements from this client's UIA tree.
        let same = unsafe { window.client.CompareElements(editor, &current) }
            .map_err(|_| Failure::Changed)?;
        if !same.as_bool() {
            return Err(Failure::Changed);
        }
        Ok(())
    };
    // SAFETY: The edit pattern is obtained only from the verified Mattermost
    // composer. A single SetValue is the only text operation. Never submit or retry.
    unsafe {
        let value = editor
            .GetCurrentPatternAs::<IUIAutomationValuePattern>(UIA_ValuePatternId)
            .map_err(|_| Failure::Compose)?;
        if value
            .CurrentIsReadOnly()
            .map_err(|_| Failure::Compose)?
            .as_bool()
        {
            return Err(Failure::Compose);
        }
        verify()?;
        if !value
            .CurrentValue()
            .map_err(|_| Failure::Compose)?
            .is_empty()
        {
            return Err(Failure::DraftExists);
        }
        target.check()?;
        value.SetValue(&text).map_err(|_| Failure::Compose)?;
        if value.CurrentValue().map_err(|_| Failure::Compose)? != text {
            return Err(Failure::Compose);
        }
    }
    // Once SetValue ran, a lost window or deadline means we cannot confirm
    // the result. Do not tell the caller to start another placement.
    verify()
        .and_then(|_| target.check())
        .map_err(|_| Failure::Compose)
}

pub(crate) struct Preview {
    window: isize,
    pid: u32,
    contact: Contact,
    body_hash: [u8; 32],
    expires: u64,
}

impl Contact {
    fn workspace(&self) -> Option<&str> {
        direct_username(&self.url)?;
        self.url.split_once("/messages/@").map(|p| p.0)
    }
}

impl Preview {
    pub(crate) fn identity(&self) -> String {
        // Both fields are ASCII and delimiter-free by direct_username's grammar.
        format!(
            "{}\n@{}",
            self.contact.workspace().unwrap_or_default(),
            direct_username(&self.contact.url).unwrap_or_default()
        )
    }

    fn write_target(&self, target: &Target, body: &str) -> Result<Target, Failure> {
        if target.window != self.window
            || target.pid != self.pid
            || self.body_hash != <[u8; 32]>::from(Sha256::digest(body.as_bytes()))
        {
            return Err(Failure::Changed);
        }
        // Resolving the editor can take long enough to cross the preview's
        // deadline. Bind every subsequent check, including the one at SetValue.
        Ok(Target {
            expires: target.expires.min(self.expires),
            ..*target
        })
    }
}

fn locate_dm(
    target: &Target,
    window: &Window,
    recipient: &str,
    workspace: Option<&str>,
) -> Result<Contact, Failure> {
    let mut workspace = workspace.map(str::to_owned);
    // A newly launched Electron window can precede its sidebar. Only repeat
    // reads while it loads. Once New DM is invoked, wait for that picker alone.
    let mut opened = false;
    let mut until = Instant::now() + Duration::from_millis(1200);
    let handle = loop {
        target.check()?;
        if !opened {
            match find_contact(window, recipient, &mut workspace) {
                Ok((contact, link)) => {
                    let _renderer = mattermost_process(contact.pid)?;
                    if active_editor(window, &contact)
                        .map_err(|_| Failure::Compose)?
                        .is_none()
                    {
                        open_contact(target, &contact, &link)?;
                    }
                    return Ok(contact);
                }
                Err(Failure::NoContact) => (),
                Err(error) => return Err(error),
            }
        }

        if let Some(handle) = picker::select(window, target, recipient)? {
            break handle;
        }
        if Instant::now() >= until {
            return Err(Failure::Changed);
        }
        if !opened && open_picker(target, window, None)? {
            opened = true;
            until = Instant::now() + Duration::from_millis(850);
            continue;
        }
        thread::sleep(Duration::from_millis(if opened { 35 } else { 80 }));
    };

    // A search result alone cannot authorize writing. Resolve the new sidebar link
    // by its canonical username and verify the active composer independently.
    let until = Instant::now() + Duration::from_millis(1100);
    loop {
        target.check()?;
        match find_contact(window, &handle, &mut workspace) {
            Ok((contact, _))
                if contact.labels == Labels::HandleOnly && !recipient.starts_with('@') =>
            {
                return Err(Failure::Ambiguous);
            }
            Ok((contact, _)) => return Ok(contact),
            Err(Failure::NoContact) if Instant::now() < until => {
                thread::sleep(Duration::from_millis(45));
            }
            Err(error) => return Err(error),
        }
    }
}

pub(crate) fn prepare(
    target: &Target,
    recipient: &str,
    body: &str,
    workspace: Option<&str>,
) -> Result<Preview, Failure> {
    if !valid_request(recipient, body) || workspace.is_some_and(|w| w.len() > 325) {
        return Err(Failure::Denied);
    }
    target.check()?;
    let _app = mattermost_process(target.pid)?;
    let window = Window::bind(target).map_err(|_| Failure::Denied)?;
    let contact = locate_dm(target, &window, recipient, workspace)?;
    let _renderer = mattermost_process(contact.pid)?;
    let editor = wait_for_editor(&window, target, &contact)?;
    // SAFETY: The editor is scoped to the verified target. Check only for
    // emptiness; no existing draft text is returned or retained.
    let value = unsafe {
        editor
            .GetCurrentPatternAs::<IUIAutomationValuePattern>(UIA_ValuePatternId)
            .and_then(|field| field.CurrentValue())
            .map_err(|_| Failure::Compose)?
    };
    if !value.is_empty() {
        return Err(Failure::DraftExists);
    }
    target.check()?;
    let preview = Preview {
        window: target.window,
        pid: target.pid,
        contact,
        body_hash: Sha256::digest(body.as_bytes()).into(),
        expires: crate::now() + 30_000,
    };
    if preview.identity().len() > 400 {
        return Err(Failure::Denied);
    }
    Ok(preview)
}

fn checked_editor(window: &Window, contact: &Contact) -> Result<IUIAutomationElement, Failure> {
    let user = direct_username(&contact.url).ok_or(Failure::Changed)?;
    let mut workspace = contact.workspace().map(str::to_owned);
    let (selected, _) =
        find_contact(window, &format!("@{user}"), &mut workspace).map_err(|_| Failure::Changed)?;
    if selected != *contact {
        return Err(Failure::Changed);
    }
    active_editor(window, contact)
        .map_err(|_| Failure::Changed)?
        .ok_or(Failure::Changed)
}

pub(crate) fn place(
    target: &Target,
    preview: Preview,
    body: &str,
    for_send: bool,
) -> Result<Option<Receipt>, Failure> {
    let target = &preview.write_target(target, body)?;
    target.check()?;
    let _app = mattermost_process(target.pid)?;
    let window = Window::bind(target).map_err(|_| Failure::Denied)?;
    let _renderer = mattermost_process(preview.contact.pid)?;
    let editor = checked_editor(&window, &preview.contact)?;
    let send = for_send
        .then(|| submission::empty(&window, &editor, preview.contact.pid))
        .transpose()?;
    place_draft(&window, target, &preview.contact, &editor, body)?;
    Ok(send.map(|button| Receipt::new(preview, window, editor, button)))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn contact() -> Contact {
        Contact {
            id: "sidebarItem_test123".to_owned(),
            display: "Jamie Doe".to_owned(),
            url: "https://chat.example.org/team/messages/@jamie_doe".to_owned(),
            pid: 123,
            labels: Labels::NameOrHandle,
        }
    }

    #[test]
    fn approval_cannot_move_to_another_window_workspace_or_body() {
        let target = Target {
            pid: 123,
            window: 784,
            expires: 1800,
        };
        let preview = Preview {
            window: target.window,
            pid: target.pid,
            contact: contact(),
            body_hash: Sha256::digest(b"Hi").into(),
            expires: 1200,
        };
        assert_eq!(
            preview.identity(),
            "https://chat.example.org/team\n@jamie_doe"
        );
        assert_eq!(
            preview.contact.workspace(),
            Some("https://chat.example.org/team")
        );
        assert!(preview.write_target(&target, "Hi").is_ok());
        assert!(preview.write_target(&target, "Edited").is_err());
        let moved = Target {
            window: 785,
            ..target
        };
        let replaced = Target { pid: 456, ..target };
        assert!(preview.write_target(&moved, "Hi").is_err());
        assert!(preview.write_target(&replaced, "Hi").is_err());
    }

    #[test]
    fn draft_write_obeys_both_request_and_preview_deadlines() {
        let target = Target {
            pid: 123,
            window: 784,
            expires: 1800,
        };
        let mut preview = Preview {
            window: target.window,
            pid: target.pid,
            contact: contact(),
            body_hash: Sha256::digest(b"Hi").into(),
            expires: 1200,
        };
        assert_eq!(preview.write_target(&target, "Hi").unwrap().expires, 1200);
        preview.expires = 2000;
        assert_eq!(preview.write_target(&target, "Hi").unwrap().expires, 1800);
        preview.expires = 0;
        let write = preview.write_target(&target, "Hi").unwrap();
        assert_eq!(crate::check_deadline(write.expires), Err(Failure::Expired));
    }

    #[test]
    fn search_pins_the_server_and_team_even_without_a_context_hint() {
        let mut expected = None;
        assert_eq!(pin_workspace(&[], &mut expected), Ok(()));
        assert_eq!(pin_workspace(&[contact()], &mut expected), Ok(()));
        assert_eq!(expected.as_deref(), Some("https://chat.example.org/team"));
        assert_eq!(pin_workspace(&[], &mut expected), Err(Failure::Changed));
        for changed in [
            "https://chat.example.org/other/messages/@jamie_doe",
            "https://second.example.org/team/messages/@jamie_doe",
        ] {
            let other = || Contact {
                url: changed.into(),
                ..contact()
            };
            assert_eq!(
                pin_workspace(&[other()], &mut expected),
                Err(Failure::Changed)
            );
            assert_eq!(
                pin_workspace(&[contact(), other()], &mut expected),
                Err(Failure::Changed)
            );
            assert_eq!(
                pin_workspace(&[other(), contact()], &mut None),
                Err(Failure::Changed)
            );
        }
        assert_eq!(pin_workspace(&[contact()], &mut expected), Ok(()));
    }

    #[test]
    fn only_one_short_plain_draft() {
        assert!(valid_request("Jørgen Smith", "Meet at 15:00?"));
        assert!(valid_request("@jamie_doe", &"a".repeat(500)));
        for body in [
            "",
            "   ",
            "/join private",
            "  /send",
            "\u{200b}/command",
            "one\ntwo",
            "one\rtwo",
            "one\0two",
            "one\u{2028}two",
            &"a".repeat(501),
        ] {
            assert!(!valid_request("Jamie", body));
        }
        for name in [
            "",
            "@",
            "@a@b",
            "@all",
            "@HERE",
            "@channel",
            "@a b",
            "#general",
            "a/b",
            "alice\nbob",
            &"a".repeat(81),
        ] {
            assert!(!valid_request(name, "Hello"));
        }
    }

    #[test]
    fn exact_sidebar_name_or_explicit_username_required() {
        let mut candidate = contact();
        assert!(candidate.matches("jamie doe"));
        assert!(candidate.matches("@Jamie_Doe"));
        for name in ["Jamie", "Jamie Doe ", "jamie_doe", "@Jamie", "@Jamie Doe"] {
            assert!(!candidate.matches(name));
        }
        candidate.id = "post_sidebarItem_test123".to_owned();
        assert!(!candidate.matches("Jamie Doe"));
    }

    #[test]
    fn ambiguous_sidebar_aliases_cannot_authorize_a_draft() {
        let mut candidates = [contact(), contact()];
        assert_eq!(unique_contact(&candidates, "Jane"), Err(Failure::NoContact));
        assert_eq!(
            unique_contact(&candidates, "Jamie Doe"),
            Err(Failure::Ambiguous)
        );
        candidates[1].id = "sidebarItem_second".to_owned();
        candidates[1].url = "https://chat.example.org/team/messages/@jdoe".to_owned();
        assert_eq!(
            unique_contact(&candidates, "Jamie Doe"),
            Err(Failure::Ambiguous)
        );
        let (index, labels) = unique_contact(&candidates, "@jdoe").unwrap();
        assert_eq!((index, labels), (1, Labels::HandleOnly));
        candidates[index].labels = labels;
        let target = &candidates[index];
        assert!(target.active("jdoe channel menu", "Write to @jdoe"));
        assert!(!target.active("Jamie Doe channel menu", "Write to @jdoe"));
        assert!(!target.active("jdoe channel menu", "Write to Jamie Doe"));
        assert!(!target.active("jdoe channel menu", "Write to @jamie_doe"));
        assert!(!target.active("Jamie Doe channel menu", "Write to Jamie Doe"));
        candidates[index].labels = Labels::NameOrHandle;
        candidates[1].display = "Jamie_Doe".to_owned();
        assert_eq!(
            unique_contact(&candidates, "@jamie_doe"),
            Err(Failure::Ambiguous)
        );
        candidates[1].display = "Jane Doe".to_owned();
        assert_eq!(
            unique_contact(&candidates, "@jdoe"),
            Ok((1, Labels::NameOrHandle))
        );
    }

    #[test]
    fn reject_channel_links_and_ambiguous_or_unsafe_routes() {
        for url in [
            "http://chat.example/team/messages/@jamie",
            "https://chat.example/team/channels/@jamie",
            "https://chat.example/team/messages/jamie",
            "https://chat.example/team/messages/@jamie/extra",
            "https://chat.example/team/messages/@jamie?foo",
            "https://chat.example/team/messages/@jamie#foo",
            "https://chat.example/team/messages/@here",
            "https://chat.example/team/messages/@channel",
            "https://user@chat.example/team/messages/@jamie",
            "https://chat.example/team/messages/@jamie%2Fextra",
            "https://chat.example/../messages/@jamie",
            "https://chat.example/team/messages/@jamie\n",
        ] {
            assert!(direct_username(url).is_none());
        }
    }

    #[test]
    fn both_header_and_editor_must_identify_the_verified_recipient() {
        let candidate = contact();
        assert!(candidate.active("Jamie Doe channel menu", "Write to @jamie_doe"));
        assert!(candidate.active("jamie_doe channel menu", "Write to Jamie Doe"));
        assert!(!candidate.active("Jamie Doe channel menu", "Write to Jamie"));
        assert!(!candidate.active("Other channel menu", "Write to Jamie Doe"));
        assert!(!candidate.active("Jamie Doe channel menu", "Write to #jamie_doe"));
        assert!(!candidate.active("Jamie Doe channel menu", "Reply to Jamie Doe"));
    }
}
