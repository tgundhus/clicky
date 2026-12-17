//! Only an explicit send request can arm a draft. Never use a keyboard
//! shortcut, search message content, or retry a click with an unknown result.
use super::*;

type Element = IUIAutomationElement;
const CELL: &str = "advancedTextEditorCell";
const SEND: &str = "Send Now";

fn extra_content(role: UIA_CONTROLTYPE_ID, class: &str, name: &str) -> bool {
    role == UIA_ImageControlTypeId
        || role == UIA_ProgressBarControlTypeId
        || role == UIA_HyperlinkControlTypeId
        || class.contains("file-preview")
        || class.contains("post-image")
        || class.contains("AdvancedTextEditor__labels")
        || name.starts_with("file thumbnail ")
}

// Require the exact center composer and button under one editor cell. A Send
// button in a thread, another workspace or a scheduling menu cannot qualify.
fn inspect(window: &Window, editor: &Element, pid: u32) -> ComResult<(Element, bool)> {
    // SAFETY: Every property comes from this UIA client's scoped, fresh query.
    unsafe {
        let client = &window.client;
        let condition = client.CreatePropertyCondition(UIA_AutomationIdPropertyId, &CELL.into())?;
        let cells = window.root.FindAll(TreeScope_Descendants, &condition)?;
        if cells.Length()? != 1 {
            return Err(E_FAIL.into());
        }
        let cell = cells.GetElement(0)?;
        if cell.CurrentProcessId()? as u32 != pid || cell.CurrentIsOffscreen()?.as_bool() {
            return Err(E_FAIL.into());
        }
        let cache = client.CreateCacheRequest()?;
        for property in [
            UIA_ControlTypePropertyId,
            UIA_ProcessIdPropertyId,
            UIA_ClassNamePropertyId,
            UIA_NamePropertyId,
            UIA_AutomationIdPropertyId,
            UIA_IsOffscreenPropertyId,
            UIA_IsEnabledPropertyId,
            UIA_IsPasswordPropertyId,
        ] {
            cache.AddProperty(property)?;
        }
        let items = cell.FindAllBuildCache(
            TreeScope_Descendants,
            &client.CreateTrueCondition()?,
            &cache,
        )?;
        let count = items.Length()?;
        if !(2..=128).contains(&count) {
            return Err(E_FAIL.into());
        }
        let mut found = false;
        let mut button = None;
        for i in 0..count {
            let item = items.GetElement(i)?;
            let role = item.CachedControlType()?;
            let name = item.CachedName()?.to_string();
            if item.CachedProcessId()? as u32 != pid
                || item.CachedIsPassword()?.as_bool()
                || extra_content(role, &item.CachedClassName()?.to_string(), &name)
            {
                return Err(E_FAIL.into());
            }
            if role == UIA_EditControlTypeId {
                if found
                    || item.CachedAutomationId()? != COMPOSER
                    || !visible(&item)?
                    || !client.CompareElements(editor, &item)?.as_bool()
                {
                    return Err(E_FAIL.into());
                }
                found = true;
            }
            if role == UIA_ButtonControlTypeId && name == SEND {
                if button.is_some() || item.CachedIsOffscreen()?.as_bool() {
                    return Err(E_FAIL.into());
                }
                button = Some((item.clone(), item.CachedIsEnabled()?.as_bool()));
            }
        }
        if !found {
            return Err(E_FAIL.into());
        }
        button.ok_or(E_FAIL.into())
    }
}

pub(super) fn empty(window: &Window, editor: &Element, pid: u32) -> Result<Element, Failure> {
    match inspect(window, editor, pid).map_err(|_| Failure::Changed)? {
        (button, false) => Ok(button),
        (_, true) => Err(Failure::DraftExists), // e.g. an attachment-only draft
    }
}

pub(crate) struct Receipt {
    preview: Preview,
    window: Window,
    editor: Element,
    button: Element,
}

impl Receipt {
    pub(super) fn new(
        mut preview: Preview,
        window: Window,
        editor: Element,
        button: Element,
    ) -> Self {
        preview.expires = preview.expires.min(crate::now() + 3000);
        Self {
            preview,
            window,
            editor,
            button,
        }
    }

    fn current(&self) -> Result<(Element, bool), Failure> {
        let contact = &self.preview.contact;
        let editor = checked_editor(&self.window, contact)?;
        let (button, enabled) =
            inspect(&self.window, &editor, contact.pid).map_err(|_| Failure::Changed)?;
        let same = |first: &Element, second: &Element| {
            // SAFETY: The same COM client owns both snapshots on this thread.
            unsafe { self.window.client.CompareElements(first, second) }.is_ok_and(|b| b.as_bool())
        };
        if !same(&self.editor, &editor) || !same(&self.button, &button) {
            return Err(Failure::Changed);
        }
        Ok((button, enabled))
    }

    pub(crate) fn submit(self, target: &Target, body: &str) -> Result<(), Failure> {
        let target = self.preview.write_target(target, body)?;
        target.check()?;
        let _app = mattermost_process(target.pid)?;
        let _renderer = mattermost_process(self.preview.contact.pid)?;
        let (button, enabled) = self.current()?;
        if !enabled {
            return Err(Failure::Changed);
        }
        // SAFETY: Both patterns are bound to the exact verified controls.
        // Check the text last. A changed draft must never be submitted.
        let value = unsafe {
            let invoke = button
                .GetCurrentPatternAs::<IUIAutomationInvokePattern>(UIA_InvokePatternId)
                .map_err(|_| Failure::Changed)?;
            let value = self
                .editor
                .GetCurrentPatternAs::<IUIAutomationValuePattern>(UIA_ValuePatternId)
                .map_err(|_| Failure::Changed)?;
            if value
                .CurrentIsReadOnly()
                .map_err(|_| Failure::Changed)?
                .as_bool()
                || value.CurrentValue().map_err(|_| Failure::Changed)? != body
            {
                return Err(Failure::Changed);
            }
            target.check()?;
            invoke.Invoke().map_err(|_| Failure::Compose)?;
            value
        };
        // Verify only local submission, never remote delivery. Repeat reads only.
        let deadline = crate::now() + 1000;
        while crate::now() < deadline {
            target.check().map_err(|_| Failure::Compose)?;
            let (_, enabled) = self.current().map_err(|_| Failure::Compose)?;
            // SAFETY: This is the same composer, reverified above.
            let current = unsafe { value.CurrentValue() }.map_err(|_| Failure::Compose)?;
            if !enabled && current.is_empty() {
                return target.check().map_err(|_| Failure::Compose);
            }
            thread::sleep(Duration::from_millis(35));
        }
        Err(Failure::Compose)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn attachment_or_extra_content_blocks_plain_submission() {
        assert!(extra_content(UIA_ImageControlTypeId, "", ""));
        assert!(extra_content(UIA_ProgressBarControlTypeId, "", ""));
        assert!(extra_content(
            UIA_GroupControlTypeId,
            "file-preview__container",
            ""
        ));
        assert!(extra_content(
            UIA_GroupControlTypeId,
            "",
            "file thumbnail upload"
        ));
        assert!(extra_content(UIA_TextControlTypeId, "post-image__size", ""));
        assert!(!extra_content(
            UIA_ButtonControlTypeId,
            "SendMessageButton",
            SEND
        ));
    }
}
