//! Connect the same opted-in provider to the live engine and spectator commentary.
use super::RadioAi;
use pitcrew_services::{
    ai::{
        calm_moments::{AskError, Request},
        AiChatService, AiModelCatalog, CalmMoments, ChatFault, SpokenLineCheck, ToolSet,
    },
    commentary::{AiAnswer, AiCancel, AiColour, AiPoll, RaceFacts},
    engine::CoachingEngine,
    logging::AppLog,
    phrases::L,
};
use std::sync::{
    atomic::{AtomicBool, Ordering},
    mpsc, Arc,
};

fn log(line: &str) {
    AppLog::sync().append(&format!("CalmMoments: {line}\n"));
}

fn answer(
    service: &AiChatService,
    request: &Request,
    cancel: &AtomicBool,
) -> Result<Option<String>, AskError> {
    let lang = L::lang();
    let question = format!(
        "{}\n\n{}",
        request.question,
        AiChatService::language_instruction(&lang)
    );
    let response = service
        .chat_with_tools(
            &request.coach,
            &question,
            &ToolSet::none(),
            120,
            Some(&lang),
            None,
            true,
            Some(cancel),
            false,
        )
        .map_err(|why| match why {
            ChatFault::Cancelled => AskError::Cancelled,
            ChatFault::Thrown(reason) => AskError::Failed(reason),
        })?;
    if response.failed {
        log(&response.text);
        return Ok(None);
    }
    if let Some(reason) = SpokenLineCheck::refuse(
        &response.text,
        &lang,
        &L::get("ui.jack.corner"),
        request.lap.as_ref(),
    ) {
        log(&reason);
        return Ok(None);
    }
    Ok(
        (!cancel.load(Ordering::Acquire) && service.calm_lines() && lang == L::lang())
            .then_some(response.text),
    )
}

struct Colour(Arc<AiChatService>);
struct Waiting {
    result: mpsc::Receiver<AiPoll>,
    session: AiCancel,
    cancelled: Arc<AtomicBool>,
}
impl Drop for Waiting {
    fn drop(&mut self) {
        self.cancelled.store(true, Ordering::Release);
    }
}
impl AiAnswer for Waiting {
    fn poll(&mut self) -> AiPoll {
        if self.session.is_cancelled() {
            self.cancelled.store(true, Ordering::Release);
            return AiPoll::Done(None);
        }
        match self.result.try_recv() {
            Ok(poll) => poll,
            Err(mpsc::TryRecvError::Empty) => AiPoll::Pending,
            Err(mpsc::TryRecvError::Disconnected) => AiPoll::Done(None),
        }
    }
}
impl AiColour for Colour {
    fn ask(
        &mut self,
        persona: &str,
        facts: &RaceFacts,
        cancel: &AiCancel,
    ) -> Result<Box<dyn AiAnswer>, String> {
        if cancel.is_cancelled() {
            return Ok(Box::new(AiPoll::Done(None)));
        }
        let service = self.0.clone();
        let request = Request {
            coach: persona.to_owned(),
            question: CalmMoments::colour_question(facts, persona),
            lap: None,
            strategy: None,
        };
        let (tx, rx) = mpsc::sync_channel(1);
        let cancelled = Arc::new(AtomicBool::new(false));
        let flag = cancelled.clone();
        std::thread::spawn(move || {
            let result = match answer(&service, &request, &flag) {
                Ok(line) => AiPoll::Done(line),
                Err(AskError::Cancelled) => AiPoll::Done(None),
                Err(AskError::Failed(e)) => AiPoll::Failed(e),
            };
            let _ = tx.send(result);
        });
        Ok(Box::new(Waiting {
            result: rx,
            session: cancel.clone(),
            cancelled,
        }))
    }
}

impl RadioAi {
    pub(in crate::desktop) fn configure_calm(&self, engine: &mut CoachingEngine) {
        let on = self.service.calm_lines()
            && self.service.is_configured()
            && !AiModelCatalog::is_cli(&self.service.provider());
        if on == engine.calm().is_some() {
            return;
        }
        if on {
            let service = self.service.clone();
            let calm = CalmMoments::new(Arc::new(move |r, c| answer(&service, r, c)), None);
            calm.on_log(Some(Box::new(log)));
            engine.set_calm(Some(Arc::new(calm)));
        } else {
            if let Some(calm) = engine.calm() {
                calm.reset();
            }
            engine.set_calm(None);
        }
        let colour = || on.then(|| Box::new(Colour(self.service.clone())) as Box<dyn AiColour>);
        let commentary = engine.commentary().clone();
        commentary.borrow_mut().ai_colour = colour();
        commentary.borrow_mut().ai_log = on.then(|| Box::new(log) as Box<dyn FnMut(&str)>);
        if let Some(replay) = engine.replay_coaches_mut() {
            replay.set_ai_colour(colour());
        }
    }
}
