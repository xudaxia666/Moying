use super::*;
impl Canvas {
    /// 一笔组成一条连续路径。高亮的透明度按整笔应用，采样点密集时不会变深。
    pub fn stroke(&self, points: &[Point], width: f32, ink: u32) {
        if let Err(e) = self.path(points, width, self.brush(ink), false, 0.) {
            *self.error.borrow_mut() = Some(e)
        }
    }
    pub fn polygon(&self, points: &[Point], ink: u32) {
        if let Err(e) = self.path(points, 0., self.brush(ink), true, 0.) {
            *self.error.borrow_mut() = Some(e)
        }
    }
    fn path(
        &self,
        points: &[Point],
        width: f32,
        brush: &ID2D1Brush,
        fill: bool,
        offset: f32,
    ) -> windows::core::Result<()> {
        let Some(first) = points.first() else { return Ok(()) };
        let p = |v: &Point| pt(v.x as f32 + offset, v.y as f32 + offset);
        unsafe {
            if points.len() == 1 {
                let e = D2D1_ELLIPSE { point: p(first), radiusX: width / 2., radiusY: width / 2. };
                self.target.FillEllipse(&e, brush);
                return Ok(());
            }
            let geometry = self.d2d.CreatePathGeometry()?;
            let sink = geometry.Open()?;
            sink.BeginFigure(
                p(first),
                if fill { D2D1_FIGURE_BEGIN_FILLED } else { D2D1_FIGURE_BEGIN_HOLLOW },
            );
            sink.AddLines(&points[1..].iter().map(p).collect::<Vec<_>>());
            sink.EndFigure(if fill { D2D1_FIGURE_END_CLOSED } else { D2D1_FIGURE_END_OPEN });
            sink.Close()?;
            if fill {
                self.target.FillGeometry(&geometry, brush, None)
            } else {
                let style = self.d2d.CreateStrokeStyle(
                    &D2D1_STROKE_STYLE_PROPERTIES {
                        startCap: D2D1_CAP_STYLE_ROUND,
                        endCap: D2D1_CAP_STYLE_ROUND,
                        lineJoin: D2D1_LINE_JOIN_ROUND,
                        miterLimit: 10.,
                        ..Default::default()
                    },
                    None,
                )?;
                self.target.DrawGeometry(&geometry, brush, width, Some(&style));
            }
            Ok(())
        }
    }

    /// 仅用固定灰阶生成 8px 格纹。源图中原始文字不能影响遮盖后的任一色块。
    pub fn mosaic(&self, rects: &[Rect], points: &[Point], width: i32) {
        let result = (|| -> windows::core::Result<()> {
            let mut data = vec![0u32; 128 * 128];
            for y in 0..128 {
                for x in 0..128 {
                    data[y * 128 + x] = crate::mosaic_color(x as _, y as _);
                }
            }
            unsafe {
                let bitmap = self.target.CreateBitmap(
                    D2D_SIZE_U { width: 128, height: 128 },
                    Some(data.as_ptr().cast()),
                    512,
                    &D2D1_BITMAP_PROPERTIES { pixelFormat: format(), dpiX: 96., dpiY: 96. },
                )?;
                let brush = self.target.CreateBitmapBrush(
                    &bitmap,
                    Some(&D2D1_BITMAP_BRUSH_PROPERTIES {
                        extendModeX: D2D1_EXTEND_MODE_WRAP,
                        extendModeY: D2D1_EXTEND_MODE_WRAP,
                        interpolationMode: D2D1_BITMAP_INTERPOLATION_MODE_NEAREST_NEIGHBOR,
                    }),
                    None,
                )?;
                let old = self.target.GetAntialiasMode();
                self.target.SetAntialiasMode(D2D1_ANTIALIAS_MODE_ALIASED);
                for &r in rects {
                    if !r.empty() {
                        self.target.FillRectangle(&frect(r), &brush)
                    }
                }
                let result =
                    self.path(points, width as f32, &brush, false, if width & 1 == 1 { 0.5 } else { 0. });
                self.target.SetAntialiasMode(old);
                result
            }
        })();
        if let Err(e) = result {
            *self.error.borrow_mut() = Some(e)
        }
    }
    pub fn rounded_clip(&self, area: Rect, radius: i32, draw: impl FnOnce()) {
        if radius <= 0 {
            self.clip(area, draw);
            return;
        }
        let r = radius.min(area.w.min(area.h) / 2) as f32;
        unsafe {
            let mask = self
                .d2d
                .CreateRoundedRectangleGeometry(&D2D1_ROUNDED_RECT {
                    rect: frect(area),
                    radiusX: r,
                    radiusY: r,
                })
                .and_then(|g| g.cast::<ID2D1Geometry>());
            let layer = self.target.CreateLayer(None);
            match (mask, layer) {
                (Ok(shape), Ok(layer)) => {
                    use std::mem::ManuallyDrop;
                    let mut params = D2D1_LAYER_PARAMETERS {
                        contentBounds: frect(area),
                        geometricMask: ManuallyDrop::new(Some(shape)),
                        maskTransform: Matrix3x2::identity(),
                        opacity: 1.,
                        ..Default::default()
                    };
                    self.target.PushLayer(&params, &layer);
                    ManuallyDrop::drop(&mut params.geometricMask);
                    draw();
                    self.target.PopLayer();
                }
                (Err(e), _) | (_, Err(e)) => *self.error.borrow_mut() = Some(e),
            }
        }
    }
}
