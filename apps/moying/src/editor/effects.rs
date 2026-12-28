use super::*;
impl Editor {
    pub(crate) fn finish(&mut self, w: &mut Window, id: u32, app: &mut App) -> Result<()> {
        if self.busy || self.doc.is_none() {
            return Ok(());
        }
        if self.long.as_ref().is_some_and(|v| v.cutting.is_some()) {
            bail!("请先应用或取消裁剪 / 删段。")
        }
        self.settle(w);
        let h = w.hwnd;
        let dest = if id == SAVE {
            let Some(path) = Destination::pick(h)? else { return Ok(()) };
            Some(path)
        } else {
            None
        };
        let share = (COPY_CLIENT..COPY_CLIENT + 5).contains(&id);
        if share && !self.client_available[(id - COPY_CLIENT) as usize] {
            bail!("未找到{}，请先打开客户端。", crate::share::CLIENTS[(id - COPY_CLIENT) as usize].name)
        }
        let text = matches!(id, EXTRACT | TRANSLATE);
        let frame = if text { Frame::default() } else { self.frame };
        let pin = self
            .frozen
            .as_ref()
            .map(|bg| self.range.inflate(frame.pad()).shift(bg.windows.desktop.x, bg.windows.desktop.y));
        let job = Export {
            doc: self.doc.as_ref().unwrap().clone(),
            frame,
            save: dest,
            copy: id == DONE || share,
            image: text || id == PIN,
            archive: self.archive.clone(),
            share,
        };
        self.busy = true;
        w.hide();
        app.export(h, job, move |app, result| {
            app.with::<Editor, _>(h, move |ed, w, app| {
                ed.busy = false;
                let ready = result.and_then(|result| {
                    if id == PIN {
                        app.pin(result.image.context("贴图数据不可用。")?, pin)?;
                    } else if text {
                        app.text_window(result.image.context("识别图片不可用。")?, id == TRANSLATE)?;
                    }
                    if share {
                        let png = result.png.context("无法准备分享图片")?;
                        let client = (id - COPY_CLIENT) as usize;
                        let sequence = result.sequence;
                        app.bus.post(move |a| {
                            if let Err(e) = a.share(client, png, sequence) {
                                a.balloon("分享截图", &format!("{e:#}"))
                            }
                        });
                    }
                    Ok(())
                });
                if let Err(e) = ready {
                    w.show();
                    platform::warn(h, "截图", &format!("{e:#}"));
                    return;
                }
                if matches!(id, DONE | SAVE) || share {
                    let mut after = ed.prefs.clone();
                    after.style = ed.style.clone();
                    if ed.long.is_none() {
                        after.style.radius = ed.frame.radius;
                        after.style.shadow = ed.frame.shadow;
                    }
                    if ed.prefs.style != after.style {
                        match app.config.save(&ed.prefs, &after) {
                            Ok(p) => app.prefs.style = p.style,
                            Err(e) => app.balloon("截图已完成，参数保存失败", &format!("{e:#}")),
                        }
                    }
                }
                ed.completed = true;
                w.close();
            });
        });
        Ok(())
    }
    pub(super) fn recognize(&mut self, w: &mut Window, app: &mut App, automatic: bool) -> Result<()> {
        self.settle(w);
        let doc = self.doc.as_ref().context("请先选择图片。")?;
        let cancel = Arc::new(AtomicBool::new(false));
        app.mask(w.hwnd, doc.clone(), cancel.clone(), automatic)?;
        self.cancel_ocr = Some(cancel);
        w.repaint();
        Ok(())
    }
}
